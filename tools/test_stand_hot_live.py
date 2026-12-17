"""Disposable end-to-end Windows hot switch run through QemuM's stand RPCs."""
import argparse
import os
from contextlib import ExitStack
import gzip
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import time
import traceback
import uuid
from unittest.mock import patch

from build import compile_switch
from test_switch_live import INIT, cpio_file, iso_boot
from test_switch_dhcp_live import LEASE_SCRIPT, acquire
from test_switch_hot_backend import guest_identity
from vm_backend import Service
from vm_stands import Store,create
from vm_stand_plan import upgrade
from vm_stand_runtime import Runtime,Host,reserve
import vm_switch

SHA='cdc1bc0efc64d8d611bf3733f54868172a545888dfd726f518bf279bcb0ff1af'
MAC='52:54:00:77:00:01'


class Serial:
    def __init__(self,listener,stack):
        sock=stack.enter_context(listener.accept()[0])
        sock.settimeout(90)
        self.stream=stack.enter_context(sock.makefile('rwb',buffering=0))
        self.wait('QEMUM_READY')
        sock.settimeout(20)

    def wait(self,token):
        lines=[]
        for _ in range(3000):
            line=self.stream.readline(8192)
            if not line:raise EOFError('guest console closed')
            text=line.decode(errors='replace').strip()
            if text==token:return lines
            if text.startswith(token.split(':')[0]+':'):raise RuntimeError(text+str(lines[-5:]))
            lines.append(text)
        raise TimeoutError(token)

    def run(self,cmd):
        token='done_'+uuid.uuid4().hex
        wire=(cmd+'; echo '+token+':$?\n').encode()
        for i in range(0,len(wire),8):
            self.stream.write(wire[i:i+8])
            time.sleep(.025)
        return self.wait(token+':0')


def https_overlay(iso):
    """Only take the TLS helper and its dependencies from the pinned test ISO."""
    import io
    import tarfile
    files={
        'ca-certificates-bundle-20261020-r0':'etc/ssl/certs/ca-certificates.crt',
        'ssl_client-1.37.0-r31':'usr/bin/ssl_client',
        'musl-1.2.6-r3':'lib/ld-musl-x86_64.so.1',
        'libssl3-3.5.9-r0':'usr/lib/libssl.so.3',
        'libcrypto3-3.5.9-r0':'usr/lib/libcrypto.so.3',
    }
    overlay=b''
    for package,member in files.items():
        raw=subprocess.check_output(['tar','-xOf',str(iso),'apks/x86_64/'+package+'.apk'])
        with tarfile.open(fileobj=io.BytesIO(raw),ignore_zeros=True) as apk:
            data=apk.extractfile(member).read()
            if package.startswith('ca-certificates'):
                if b'BEGIN CERTIFICATE' not in data:raise ValueError(member)
                overlay+=cpio_file('etc/ssl',b'',0o040755)+cpio_file('etc/ssl/cert.pem',data,0o100644)
                continue
            if not data.startswith(b'\x7fELF'):raise ValueError(member)
            overlay+=cpio_file('bin/ssl_client' if package.startswith('ssl_client') else
                               'lib/'+Path(member).name,data)
    return overlay


def run(root,report,live):
    iso=Path(os.environ.get('QEMUM_TEST_ISO',Path.home()/'Downloads/alpine-virt-3.24.3-x86_64.iso'))
    image=iso.read_bytes()
    if hashlib.sha256(image).hexdigest()!=SHA:raise ValueError('Alpine ISO checksum mismatch')
    boot=iso_boot(image)
    overlay=https_overlay(iso) if report.get('external') else b''
    overlay+=cpio_file('init',INIT)+cpio_file('qemum-lease',LEASE_SCRIPT)+cpio_file('TRAILER!!!',b'',0)
    (root/'kernel').write_bytes(boot['vmlinuz-virt'])
    (root/'initrd').write_bytes(boot['initramfs-virt']+gzip.compress(overlay,mtime=0))
    (root/'modloop').write_bytes(boot['modloop-virt'])
    subprocess.run(['qemu-img','convert','-f','raw','-O','qcow2',str(root/'modloop'),str(root/'base.qcow2')],check=True)
    compile_switch(root/'helper')
    if report.get('recovery_gui') or report.get('route_gui') or 'T08' in report.get('nic_cases',[]):
        from test_nic_recovery_gui import build_recovery, check_recovery
        build_recovery(root)
    if report.get('faults'):
        from stand_hot_faults import build_dialog
        build_dialog(root)
    (root/'machines').mkdir()
    names=['hot-'+root.name[-8:]+'-'+str(i) for i in range(4)]
    with ExitStack() as stack:
        consoles=[]
        with ExitStack() as leases:
            for i,name in enumerate(names):
                listener=stack.enter_context(reserve())
                listener.listen(1)
                listener.settimeout(10)
                consoles.append(listener)
                disk=root/(name+'.qcow2')
                shutil.copyfile(root/'base.qcow2',disk)
                kernel=shutil.copyfile(root/'kernel',root/(name+'.kernel'))
                initrd=shutil.copyfile(root/'initrd',root/(name+'.initrd'))
                data=dict(label=name,disk_path=str(disk),disk_format='qcow2',iso_path='',ram_mb=192,cores=1,
                          launch_profile='tcg',qmp_port=leases.enter_context(reserve()).getsockname()[1],
                          vga='none',network_adapters=[dict(id='lan',model='virtio-net-pci',type='user',
                          mac=MAC[:-1]+str(i+1))],extra_args=['-display','none','-monitor','none',
                          '-serial','tcp:127.0.0.1:'+str(listener.getsockname()[1]),'-kernel',str(kernel),
                          '-initrd',str(initrd),'-append','console=ttyS0 panic=1 net.ifnames=0'])
                if report.get('dash_net') and i<2:
                    data['network_adapters'].append(dict(id='aux',type='user',model='virtio-net-pci',
                        mac='52:54:00:78:00:0'+str(i+1)))
                (root/'machines'/(name+'.json')).write_text(json.dumps(data),encoding='utf-8')
        row=upgrade(create('Hot test',names))
        row.update(schema_version=6,multicast=[],switches=[])
        for i,label in enumerate('AB'):
            prefix='10.38.'+str(i+1)+'.'
            row['switches'].append(dict(id=uuid.uuid4().hex,name=label,
                members=[dict(vm=n,nic='lan') for n in names[i*2:i*2+2]],
                ipv4=dict(mode='dhcp-reserved',subnet=prefix+'0/24',server=prefix+'1',
                          pool_start=prefix+'10',pool_end=prefix+'19',reservations=[dict(mac=MAC,ip=prefix+'50')])))
        if report.get('dash_net'):
            from stand_dash_net import prepare
            prepare(root,row,names,report.get("auto_ui"))
        row=Store(root).save(row,0)
        a,b=[g['id'] for g in row['switches'][:2]]
        rpc=dict(id=row['id'],revision=row['revision'])
        service=Service(root)
        service.switch_helper=root/'helper/QemuM.Switch.exe'
        children=[]
        popen=vm_switch.subprocess.Popen
        def track(cmd,*args,**kw):
            child=popen(cmd,*args,**kw)
            if isinstance(cmd,list) and str(cmd[0])==str(service.switch_helper):children.append(child)
            return child
        stack.enter_context(patch('vm_switch.subprocess.Popen',side_effect=track))
        def finish(plan):
            service.stand_execute(dict(plan_id=plan['id'],confirm=plan['id']))
            job=service.stand_runtime.jobs[plan['id']]
            job['thread'].join(300)
            status=service.stand_status(dict(operation_id=plan['id']))
            if status['state']!='completed':raise RuntimeError(str(status))
        try:
            nic=report.get('nic')
            opts=dict(prepare_nic=dict(vm=names[0],network_id=b)) if nic else dict(hot=dict(vm=names[0],nic='lan'))
            if report.get('dash_net'):opts={}
            plan=service.stand_plan(dict(id=row['id'],**opts))
            if nic:
                assert plan['nic_slot']['port_id']==2 and b+'-2' in plan['ports']
                assert 'rp1' in plan['warning']
            report['checks'].append('plan')
            if not live:
                report['plan_only']=True
                return
            finish(plan)
            report['checks'].append('native stand launch')
            guest,left,right,neighbor=[Serial(sock,stack) for sock in consoles]
            for peer,addr in [(left,'10.38.1.70'),(right,'10.38.2.70'),(neighbor,'10.38.2.71')]:
                peer.run('ip link set eth0 up && ip addr add '+addr+'/24 dev eth0')
            initial=guest_identity(guest)
            assert MAC in initial,initial
            acquire(guest,'eth0','10.38.1.50')
            guest.run('ping -c 1 -W 2 10.38.1.70')
            if not nic and not report.get('dash_net'):
                state=service.stand_hot_network(rpc)
                assert state['choice']==a and state['connected'],state
            nat_process=None
            if report.get('dash_net'):
                from stand_dash_net import exercise
                snapshot=(root/'machines'/(names[0]+'.json')).read_bytes()
                permanent,temporary=exercise(root,service,row,names,guest,left,neighbor,report)
            elif report.get('nic_cases'):
                from stand_nic_cases import run_cases
                old_request=run_cases(root,service,rpc,names,guest,right,initial,guest_identity,report)
                neighbor.run('ping -c 1 -W 2 10.38.2.70')
            elif nic:
                snapshot=(root/'machines'/(names[0]+'.json')).read_bytes()
                before=service.stand_overview(rpc)['nic_hotplug']
                assert before['state']=='available'
                request=dict(plan=before['plan'],operation_id=uuid.uuid4().hex)
                result=service.stand_nic_add(request)
                assert result['state']=='attached',result
                if not report.get('remove'):
                    assert service.stand_nic_add(request)==result
                view=service.stand_overview(rpc)['nic_hotplug']
                assert view['state']=='attached' and len(view['adapters'])==1
                mac=view['adapters'][0]['mac']
                guest.run('for i in 1 2 3 4 5; do grep -l '+mac+' /sys/class/net/*/address > /tmp/added && break; sleep 1; done; test -s /tmp/added')
                guest.run('d=$(cut -d/ -f5 /tmp/added); ip link set "$d" up && ip addr add 10.38.2.90/24 dev "$d"')
                guest.run('ping -I "$(cut -d/ -f5 /tmp/added)" -c 2 -W 2 10.38.2.70')
                right.run('ping -c 1 -W 2 10.38.2.90')
                guest.run('ping -c 1 -W 2 10.38.1.70')
                assert guest_identity(guest)==initial
                assert snapshot==(root/'machines'/(names[0]+'.json')).read_bytes()
                report['checks'].append(dict(nic=mac,primary=initial,operation=result))
                if report.get('remove'):
                    from vm_nic_remove import Removal
                    op=uuid.uuid4().hex
                    removal=dict(plan=view['remove']['plan'],confirm=mac,operation_id=op)
                    # Interrupt the controller after device absence has been persisted.
                    with patch.object(Removal,'finish_cleanup',side_effect=InterruptedError('test-reopen')):
                        try:
                            service.stand_nic_remove(removal)
                        except InterruptedError as error:
                            assert str(error)=='test-reopen'
                        else:
                            raise AssertionError('device removal was not confirmed')
                    service.stand_runtime.close()
                    service.stand_runtime=Runtime(root,Host(service))
                    pending=service.stand_overview(rpc)['nic_hotplug']
                    assert pending['state']=='cleanup_pending' and not pending['adapters'],pending
                    guest.run('! grep -q '+mac+' /sys/class/net/*/address && ! ip route | grep -q 10.38.2.0')
                    if report.get('recovery_gui'):
                        check_recovery(root,row['id'],names[0])
                        journal=service.stand_runtime._journal(row['id'])
                        assert not journal.get('nic_pending')
                        record=journal['nic_operations'][op]
                        assert record['state']=='detached' and record['reason']=='reconciled',record
                        from vm_nic_hotplug import reply
                        recovered=reply(record)
                        report['checks'].append('T13: new GUI process, Escape, recovery, member status, event')
                    else:
                        recovered=service.stand_nic_recover(dict(id=row['id'],operation_id=op,confirm=op))
                    assert recovered['state']=='detached',recovered
                    assert service.stand_nic_remove(removal)==recovered
                    after=service.stand_overview(rpc)
                    assert after['nic_hotplug']['state']=='available'
                    port=after['networks'][b]['status']['ports'][view['plan']['port_id']]
                    assert not port['connected'] and not port.get('claim') and not port['authorized']
                    guest.run('ping -c 2 -W 2 10.38.1.70')
                    assert guest_identity(guest)==initial
                    neighbor.run('ping -c 1 -W 2 10.38.2.70')
                    report['checks'].append(dict(removal=recovered,port_free=True,primary=initial))
                    print('unplug, controller reopen, cleanup, duplicate and neighbors PASS',flush=True)
                else:
                    print('temporary NIC, duplicate, A+B traffic, unchanged profile PASS',flush=True)
            elif report.get('faults'):
                from stand_hot_faults import exercise
                nat_process=exercise(root,service,rpc,state,a,b,guest,right,neighbor,initial,report)
            else:
                for key,ip,peer in [(b,'10.38.2.50','10.38.2.70'),('nat','10.0.2.15','10.0.2.2'),(a,'10.38.1.50','10.38.1.70')]:
                    request=dict(rpc,target=key,**{k:state[k] for k in ('run','epoch','operation')})
                    state=service.stand_hot_network(request)
                    assert state['connected'] and state['choice']==key and state['epoch']==request['epoch']+1,state
                    guest.run('ip -4 addr flush dev eth0 scope global')
                    acquire(guest,'eth0',ip)
                    guest.run('ping -c 1 -W 2 '+peer)
                    neighbor.run('ping -c 1 -W 2 10.38.2.70')
                    assert guest_identity(guest)==initial
                    report['checks'].append(dict(address=ip,peer=peer,epoch=state['epoch'],identity=initial))
                    print(ip,'PASS',flush=True)
                    if key==b:
                        service.stand_runtime.close()
                        service.stand_runtime=Runtime(root,Host(service))
                        assert service.stand_hot_network(rpc)==state
                        report['checks'].append('runtime reopen')
                        if report.get('route_gui'):
                            relay=service.stand_runtime._journal(row['id'])['hot']['relay'].copy()
                            for cycle in (1,2):
                                check_recovery(root,row['id'],names[0],'route:'+b)
                                observed=json.loads((root/'observed.json').read_text(encoding='utf-8-sig'))
                                assert observed==state and service.stand_hot_network(rpc)==state
                                assert service.stand_runtime._journal(row['id'])['hot']['relay']==relay
                                assert guest_identity(guest)==initial
                                guest.run('ping -c 1 -W 2 '+peer)
                                report['checks'].append('MainWindow restart %d: route, epoch, operation, relay and traffic unchanged'%cycle)
            finish(service.stand_plan(dict(id=row['id'],action='stop',force=True)))
            assert not service.stand_runtime._journal(row['id']).get('hot')
            for child in children:child.wait(8)
            if nic:
                final=service.stand_runtime._journal(row['id'])
                assert not any(final.get(k) for k in ('nic_attached','nic_slot','nic_pending','switches'))
                assert not list((root/'stand-runtime/active').glob('*.lock'))
                report['checks'].append('temporary relay, switches and markers cleared')
            if report.get('dash_net'):
                assert not list((root/'stand-runtime/active').glob('*.lock'))
                finish(service.stand_plan(rpc))
                cold=[Serial(sock,stack) for sock in consoles]
                cold[0].run('grep -q '+permanent+' /sys/class/net/*/address && ! grep -q '+temporary+' /sys/class/net/*/address')
                assert not service.stand_hot_network(dict(rpc,endpoint=dict(vm=names[0],nic='aux')))['cable']
                assert snapshot==(root/'machines'/(names[0]+'.json')).read_bytes()
                finish(service.stand_plan(dict(id=row['id'],action='stop',force=True)))
                for child in children:child.wait(8)
                assert not list((root/'stand-runtime/active').glob('*.lock'))
                report['checks'].append('saved MAC and cable restored, temporary absent, profile unchanged, markers clear')
            if 'T10' in report.get('nic_cases',[]):
                from stand_nic_cases import denied, Conflict
                denied(lambda: service.stand_nic_add(old_request),'Запуск или сеть стенда изменились',Conflict)
                assert not service.stand_runtime._journal(row['id']).get('nic_pending')
                report['checks'].append('T10: old plan rejected after actual shutdown')
            if report.get('remove'):
                plan=service.stand_plan(dict(id=row['id']))
                assert 'nic_slot' not in plan  # cold auto-preparation may expose free slots
                finish(plan)
                cold=[Serial(sock,stack) for sock in consoles]
                cold[0].run('test -e /sys/class/net/eth0 && ! grep -q '+mac+' /sys/class/net/*/address')
                assert snapshot==(root/'machines'/(names[0]+'.json')).read_bytes()
                assert not service.stand_overview(rpc).get('nic_hotplug',{}).get('adapters')
                finish(service.stand_plan(dict(id=row['id'],action='stop',force=True)))
                for child in children:child.wait(8)
                assert not list((root/'stand-runtime/active').glob('*.lock'))
                report['checks'].append('cold launch without temporary adapter')
                print('cold launch and unchanged profile PASS',flush=True)
            if nat_process:
                from stand_hot_faults import wait_until
                wait_until(lambda:not vm_switch.alive(nat_process),'NAT process still running')
                assert not list((root/'stand-runtime/active').glob('*.lock'))
                report['checks'].append('NAT exited and active markers cleared')
            report['checks'].append('shutdown')
            if report.get('https_error'):raise AssertionError(report['https_error'])
            report['passed']=True
        finally:
            service.stand_runtime.close()
            for job in service.stand_runtime.jobs.values():job['thread'].join(15)
            for session in list(service.sessions.values()):
                child=session['process']
                if child.poll() is None:child.kill()
                child.wait(10)
            for child in children:
                if child.poll() is None:child.kill()
                child.wait(10)
            service.close()


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--route-gui',action='store_true',help='verify route from two new MainWindow processes')
    parser.add_argument('--live',action='store_true')
    parser.add_argument('--faults',action='store_true',help='run only failure, recovery, isolation and cleanup scenarios')
    parser.add_argument('--nic',action='store_true',help='only the 5B stand NIC addition')
    parser.add_argument('--remove',action='store_true',help='5B unplug, interrupted cleanup and cold restart')
    parser.add_argument('--recovery-gui',action='store_true',help='recover interrupted removal from a new MainWindow process')
    from stand_nic_cases import CASES
    parser.add_argument('--nic-cases',nargs='+',choices=CASES,help='selected 5B acceptance cases on one temporary stand')
    parser.add_argument('--dash-net',action='store_true',help='interactive build 9 delta, opens MainWindow twice')
    parser.add_argument('--auto-ui',action='store_true',help='verify dashboard in two isolated MainWindow processes with --dash-net')
    parser.add_argument('--external',action='store_true',help='explicitly allow outbound DNS/HTTPS in --dash-net')
    args=parser.parse_args()
    if args.auto_ui and not args.dash_net:parser.error('--auto-ui requires --dash-net')
    if args.external and not args.dash_net:parser.error('--external requires --dash-net')
    if args.dash_net and (not args.live or args.faults or args.nic or args.remove or args.nic_cases or args.recovery_gui):
        parser.error('use --live --dash-net separately')
    if args.nic_cases:
        if not args.live or args.remove or args.recovery_gui or args.faults:
            parser.error('--nic-cases requires --live without --remove, --recovery-gui or --faults')
        args.nic=True
    if args.route_gui and (args.dash_net or not args.live or args.nic or args.nic_cases or args.remove or args.faults or args.recovery_gui):
        parser.error('--route-gui requires --live alone')
    if args.recovery_gui:
        if not args.live:parser.error('--recovery-gui requires --live')
        args.remove=True
    if args.remove:args.nic=True
    if args.nic and args.faults:parser.error('choose one test')
    if not __debug__:parser.error('Assertions must be enabled')
    if os.environ.get('QEMUM_TEST_DIR'):
        folder=Path(tempfile.mkdtemp(prefix='qemum-live-',dir=os.environ['QEMUM_TEST_DIR'])).resolve()
    else:
        folder=Path('C:/workspace/qemum-5b' if args.nic else 'C:/workspace/qemum-4b')/uuid.uuid4().hex
        if args.dash_net:folder=Path(tempfile.mkdtemp(prefix='qemum-dash-')).resolve()
        else:folder.mkdir(parents=True)
    report=dict(passed=False,checks=[],route_gui=args.route_gui,live=args.live,faults=args.faults,nic=args.nic,remove=args.remove,recovery_gui=args.recovery_gui,nic_cases=list(dict.fromkeys(args.nic_cases or [])))
    if args.dash_net:
        report.update(dash_net=True,external=args.external,auto_ui=args.auto_ui)
        print(folder,flush=True)
    try:
        with tempfile.TemporaryDirectory(dir=folder) as temp:run(Path(temp),report,args.live)
    except Exception:
        report.update(passed=False,error=traceback.format_exc())
        raise
    finally:
        (folder/'results.json').write_text(json.dumps(report,indent=2,ensure_ascii=False),encoding='utf-8')
        print(folder/'results.json',flush=True)
        print(json.dumps(report,ensure_ascii=False),flush=True)

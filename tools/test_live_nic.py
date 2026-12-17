"""Opt-in disposable Windows NET-06 matrix. No installed guest or external network needed."""
import argparse
import subprocess
from contextlib import ExitStack
import gzip
import hashlib
import json
from pathlib import Path
import tempfile
import time
import uuid

from build import ROOT,compile_switch
from test_switch_live import INIT,cpio_file,iso_boot
from test_stand_hot_live import SHA,Serial
from vm_backend import Service
from vm_dashboard import snapshot
from vm_live_nic import MODELS
from vm_stand_runtime import reserve
from vm_stands import Store,create
from vm_stand_plan import upgrade


def interrupted_remove(service,request,route):
    """Interrupt after real guest removal while the Windows mutex is held."""
    import vm
    from concurrent.futures import ThreadPoolExecutor
    from unittest.mock import patch
    original=vm.qmp_command
    events=[]
    def reject(call,args,why):
        try:call(args)
        except ValueError as exc:
            assert why in str(exc),str(exc)
            print('PASS rejected:',exc,flush=True)
        else:raise AssertionError('unsafe operation admitted')
    def intercept(name,port,cmd,*args,**kw):
        reply=original(name,port,cmd,*args,**kw)
        if cmd=='device_del':
            events.append(reply)
            with ThreadPoolExecutor(max_workers=2) as pool:
                tasks=[pool.submit(reject,call,arg,'выполняется операция') for call,arg in
                       [(service.live_nic,request),(service.stand_hot_network,route)]]
                for task in tasks:task.result(timeout=10)
            raise TimeoutError('simulated lost QMP reply')
        return reply
    with patch.object(vm,'qmp_command',intercept):
        try:service.live_nic(request)
        except TimeoutError as exc:assert 'simulated' in str(exc)
        else:raise AssertionError('expected lost reply')
    assert events==['DEVICE_DELETED'],events
    reject(service.stand_hot_network,route,'Сначала сверь')
    print('PASS T08/T10 real DEVICE_DELETED, two concurrent requests blocked',flush=True)


def run(root,iso,profile,stand,persistence=False):
    image=iso.read_bytes()
    assert hashlib.sha256(image).hexdigest()==SHA
    boot=iso_boot(image)
    (root/'kernel').write_bytes(boot['vmlinuz-virt'])
    (root/'initrd').write_bytes(boot['initramfs-virt']+gzip.compress(cpio_file('init',INIT)+cpio_file('TRAILER!!!',b'',0)))
    (root/'machines').mkdir()
    names=['net06-'+uuid.uuid4().hex[:8] for _ in range(2 if stand else 1)]
    name=names[0]
    with ExitStack() as stack:
        consoles=[]
        for j,n in enumerate(names):
            disk=root/(n+'.qcow2')
            (root/'modloop').write_bytes(boot['modloop-virt'])
            subprocess.run(['qemu-img','convert','-f','raw','-O','qcow2',str(root/'modloop'),str(disk)],check=True)
            for part in ('kernel','initrd'):
                (root/(n+part)).write_bytes((root/part).read_bytes())
            listener=stack.enter_context(reserve())
            listener.listen(2)
            listener.settimeout(35)
            consoles.append(listener)
            with reserve() as lease:port=lease.getsockname()[1]
            data=dict(label=n,disk_path=str(disk),disk_format='qcow2',iso_path='',ram_mb=320,cores=1,
                      launch_profile=profile,qmp_port=port,vga='none',
                      network_adapters=[dict(id='lan'+str(i),type='user',restrict=True,model=m,
                           mac=f'52:54:00:18:0{j}:0{i}') for i,m in enumerate(MODELS,1)],
                      extra_args=['-display','none','-monitor','none','-serial','tcp:127.0.0.1:'+str(listener.getsockname()[1]),
                                  '-kernel',str(root/(n+'kernel')),'-initrd',str(root/(n+'initrd')),'-append','console=ttyS0 panic=1 net.ifnames=0'])
            if persistence and j==0:
                from test_dashboard_nat import udp_lease
                with reserve() as tcp,udp_lease() as udp,reserve() as other:
                    ports=(tcp.getsockname()[1],udp.getsockname()[1])
                    rules=[f'tcp:127.0.0.1:{ports[0]}-:8080',f'udp:127.0.0.1:{ports[1]}-:5353']
                    data['network_adapters'][0]['hostfwd']=rules+[f'tcp:127.0.0.1:{other.getsockname()[1]}-10.0.2.16:80']
            (root/'machines'/(n+'.json')).write_text(json.dumps(data),encoding='utf8')
        original=(root/'machines'/(name+'.json')).read_bytes()
        service=Service(root)
        scope=''
        if stand:
            compile_switch(root/'helper')
            service.switch_helper=root/'helper/QemuM.Switch.exe'
            row=upgrade(create('NET06',names))
            row.update(schema_version=6,multicast=[],switches=[])
            for i in range(1,2 if persistence else 5):
                group=dict(id=uuid.uuid4().hex,name='LAN'+str(i),members=[dict(vm=n,nic='lan'+str(i)) for n in names])
                if i==2:
                    vlan=uuid.uuid4().hex
                    group['segments']=[dict(id=vlan,vlan=20,name='Blue')]
                    for member in group['members']:member.update(mode='access',segments=[vlan])
                row['switches'].append(group)
            row=Store(root).save(row,0)
            scope=row['id']
        def job(action):
            plan=service.stand_plan(dict(id=scope,action=action,force=action=='stop'))
            service.stand_execute(dict(plan_id=plan['id'],confirm=plan['id']))
            service.stand_runtime.jobs[plan['id']]['thread'].join(240)
            result=service.stand_status(dict(operation_id=plan['id']))
            assert result['state']=='completed',str(result)[-1600:]
        def start():
            if stand:job('start')
            else:service.start(dict(name=name))
            guests=[Serial(sock,stack) for sock in consoles]
            for g in guests:g.run('modprobe e1000 && modprobe e1000e && sleep 1')
            if stand and not persistence:
                guests[1].run("p=$(dirname $(grep -l 52:54:00:18:01:02 /sys/class/net/*/address)); p=${p##*/}; ip link set $p up && ip addr add 192.0.2.2/24 dev $p")
            return guests[0]
        def stop():
            if stand:job('stop')
            else:
                service.control(dict(name=name,action='quit',confirm=name))
                service.sessions[name]['process'].wait(15)
        def view():
            item=snapshot(service,{name:'running'},dict(active=name))['machines'][name]
            assert item.get('nic_revision'),item.get('problem') or item
            return item
        def change(i,action,**kw):
            item=view()
            card=next((x for x in item['cards'] if x.get('managed')==i),{})
            args=dict(name=name,vm_epoch=item['epoch'],stand_id=scope,revision=item['nic_revision'],
                      index=i,action=action,mac=card.get('mac'),confirm=card.get('mac'),last=True,**kw)
            reply=service.live_nic(args)
            print(i,action,reply,flush=True)
            assert 'отклонен' not in reply['message']
            return reply['mac']
        try:
            guest=start()
            print('started',profile,'stand' if stand else 'single',flush=True)
            if persistence:
                def check_forwards():
                    card=next(c for c in view()['cards'] if c['id']=='lan1')
                    assert card['rules']==rules and card['dropped']==1 and card['choice']=='external',card
                    for lease,port in zip((reserve,udp_lease),ports):
                        try:
                            with lease(port):raise AssertionError('missing forward')
                        except OSError as exc:assert exc.winerror in (10013,10048)
                extra=change(5,'add',model='virtio-net-pci',target='nat',save=True)
                guest.run('sleep 1; grep -q '+extra+' /sys/class/net/*/address')
                change(5,'remove',save=True)
                guest.run('! grep -q '+extra+' /sys/class/net/*/address')
                card=next(c for c in view()['cards'] if c['id']=='lan1')
                args={k:card[k] for k in ('endpoint','operation','run','epoch','cable_epoch')}
                service.stand_hot_network(dict(args,id=scope,revision=row['revision'],target='external',
                                               allow_external=True,save=True))
                check_forwards()
                print('PASS saved TCP and UDP, one incompatible rule reported',flush=True)
                stop()
                with reserve(ports[0]),udp_lease(ports[1]):pass
                guest=start()
                check_forwards()
                guest.run('! grep -q '+extra+' /sys/class/net/*/address')
                assert len(view()['cards'])==4 and (root/'machines'/(name+'.json')).read_bytes()==original
                stop()
                with reserve(ports[0]),udp_lease(ports[1]):pass
                print('PASS cold restore TCP/UDP, permanent removal, original profile intact, clean shutdown',flush=True)
                return
            for i,m in enumerate(MODELS,1):
                mac=change(i,'remove')
                if i<4:guest.run('! grep -q '+mac+' /sys/class/net/*/address')
                else:guest.run('! grep -q 0x8139 /sys/bus/pci/devices/*/device')
                assert change(i,'restore',model=m)==mac
                guest.run('sleep 1; '+('grep -q '+mac+' /sys/class/net/*/address' if i<4 else 'grep -q 0x8139 /sys/bus/pci/devices/*/device'))
            change(1,'replace',model='e1000',save=True)
            guest.run('sleep 1; grep -q 52:54:00:18:00:01 /sys/class/net/*/address')
            change(2,'replace',model='rtl8139')
            change(3,'replace',model='e1000e')
            extra=change(5,'add',model='virtio-net-pci',target=vlan if stand else 'nat',save=True)
            guest.run('sleep 1; grep -q '+extra+' /sys/class/net/*/address')
            if stand:
                added=next(x for x in view()['cards'] if x.get('managed')==5)
                assert added['choice']==vlan and added['connected'],added
                guest.run('p=$(dirname $(grep -l '+extra+' /sys/class/net/*/address)); p=${p##*/}; ip link set $p up && ip addr add 192.0.2.1/24 dev $p && ping -c 2 -W 2 -I $p 192.0.2.2')
                print('guest traffic via hot-added VLAN 20 PASS',flush=True)
                req={k:added[k] for k in ('endpoint','operation','run','epoch','cable_epoch')}
                assert service.stand_hot_network(dict(req,id=scope,revision=row['revision'],target='nat'))['choice']=='nat'
                guest.run('p=$(dirname $(grep -l '+extra+' /sys/class/net/*/address)); p=${p##*/}; ! ping -c 1 -W 1 -I $p 192.0.2.2')
                print('isolated NAT no longer reaches VLAN peer PASS',flush=True)
            else:
                change(5,'cable')
                change(5,'cable')
                change(1,'nat',target='nat')
                change(1,'nat',target='profile',allow_external=True)
            for i in range(6,9):change(i,'add',model=MODELS[i-5],target='nat')
            assert len([c for c in view()['cards'] if c.get('present')])==8
            if stand:
                current=view()
                card=next(c for c in current['cards'] if c.get('managed')==5)
                route={k:card[k] for k in ('endpoint','operation','run','epoch','cable_epoch')}
                route.update(id=scope,revision=row['revision'],target=vlan)
                interrupted_remove(service,dict(name=name,vm_epoch=current['epoch'],stand_id=scope,
                    revision=current['nic_revision'],index=5,action='remove',mac=extra,confirm=extra),route)
                assert view()['nic_pending']==5
                change(5,'reconcile')
                try:service.stand_hot_network(route)
                except ValueError as exc:assert 'Карта снята' in str(exc),exc
                else:raise AssertionError('removed NIC changed route')
                assert change(5,'restore')==extra
                guest.run('sleep 1; grep -q '+extra+' /sys/class/net/*/address')
            for i in range(8,0,-1):change(i,'remove')
            assert not any(c.get('present') for c in view()['cards'])
            change(1,'restore')
            stop()
            guest=start()
            current=view()
            assert len(current['cards'])==5 and current['cards'][0]['model']=='e1000',current
            guest.run('grep -q '+extra+' /sys/class/net/*/address')
            if stand:assert current['cards'][-1]['choice']==vlan
            assert (root/'machines'/(name+'.json')).read_bytes()==original
            stop()
            print('PASS cold boot, saved model and MAC, temporary changes discarded, profile unchanged',flush=True)
        finally:
            if stand and any(s['process'].poll() is None for s in service.sessions.values()):
                try:stop()
                except Exception as error:print('Stop failed:',error)
            for session in list(service.sessions.values()):
                child=session['process']
                if child.poll() is None:child.kill()
                child.wait(10)
            if stand:
                from vm_switch import Manager
                manager=Manager(root,service.switch_helper)
                for record in service.stand_runtime._journal(scope).get('switches',{}).values():
                    for retry in range(20):
                        try:
                            if manager.check(record):manager.stop(record)
                            break
                        except Exception:
                            if retry==19:raise
                            time.sleep(.5)
            service.close()


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--live',action='store_true',required=True)
    parser.add_argument('--iso',type=Path,required=True)
    parser.add_argument('--profile',choices=['tcg','whpx'],default='tcg')
    parser.add_argument('--stand',action='store_true')
    parser.add_argument('--persistence',action='store_true',help='Test external NAT with loopback TCP/UDP forwards and a cold start')
    args=parser.parse_args()
    if args.persistence and not args.stand:parser.error('--persistence requires --stand')
    if not __debug__:parser.error('Assertions required')
    with tempfile.TemporaryDirectory(dir=ROOT/'build',prefix='net06-') as tmp:
        run(Path(tmp),args.iso,args.profile,args.stand,args.persistence)

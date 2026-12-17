"""Live NAT and loopback test. Optional Alpine guest uses HTTP to example.com."""
import os
import socket
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import uuid

from build import ROOT, HIDDEN, compile_switch
sys.path.insert(0,str(ROOT/'src/backend'))
from vm_hot_network import RelayControl
from vm_runtime import ProcessWatcher
from vm_stand_runtime import Host, reserve
from vm_switch import alive
from vm_dashboard import process_counters
from vm_network_plan import forwards


def udp_lease(port=0):
    sock=socket.socket(socket.AF_INET,socket.SOCK_DGRAM)
    try:
        sock.setsockopt(socket.SOL_SOCKET,socket.SO_EXCLUSIVEADDRUSE,1)
        sock.bind(('127.0.0.1',port))
        return sock
    except Exception:
        sock.close()
        raise



def wait(check,detail):
    deadline=time.monotonic()+10
    while not check():
        if time.monotonic()>deadline:raise AssertionError(detail)
        time.sleep(.05)


def boot_guest(root,exe,port,iso,stack):
    import gzip,hashlib
    from test_switch_live import Guest,INIT,iso_boot,cpio_file
    from test_switch_dhcp_live import LEASE_SCRIPT
    from test_stand_hot_live import SHA
    raw=iso.read_bytes()
    if hashlib.sha256(raw).hexdigest()!=SHA:raise ValueError('Unexpected Alpine fixture')
    boot=iso_boot(raw)
    (root/'kernel').write_bytes(boot['vmlinuz-virt'])
    (root/'modloop').write_bytes(boot['modloop-virt'])
    overlay=cpio_file('init',INIT)+cpio_file('qemum-lease',LEASE_SCRIPT)+cpio_file('TRAILER!!!',b'',0)
    (root/'initrd').write_bytes(boot['initramfs-virt']+gzip.compress(overlay))
    return Guest([exe,'-name','nat-'+uuid.uuid4().hex,'-accel','tcg','-m','256','-nodefaults','-display','none','-monitor','none',
        '-serial','stdio','-no-reboot','-kernel',str(root/'kernel'),'-initrd',str(root/'initrd'),
        '-append','console=ttyS0 panic=1 net.ifnames=0','-netdev',f'socket,id=guest,connect=127.0.0.1:{port}',
        '-device','virtio-net-pci,netdev=guest','-drive','if=virtio,format=raw,readonly=on,file='+str(root/'modloop')],
        root/'guest.log',stack)


def exercise(root,exe,iso=None):
    from contextlib import ExitStack
    stack=ExitStack()
    compile_switch(root)
    relay=RelayControl(root,root/'QemuM.Switch.exe')
    host=Host(None)
    with reserve() as lease:port=lease.getsockname()[1]
    record=relay.launch(port,lambda _:None)
    process=None
    targets=[]
    try:
        guest=boot_guest(root,exe,port,iso,stack) if iso else None
        process=guest.child if guest else subprocess.Popen([exe,'-name','test-'+uuid.uuid4().hex,'-no-user-config','-machine','none',
            '-accel','tcg,tb-size=4','-m','16M','-nodefaults','-display','none','-monitor','none',
            '-netdev',f'socket,id=guest,connect=127.0.0.1:{port}'],creationflags=HIDDEN)
        watcher=ProcessWatcher(process.pid)
        try:identity=dict(pid=process.pid,created=watcher.creation_time)
        finally:watcher.close()
        relay.authorize(record,identity)
        wait(lambda:relay.status(record)['guest_connected'],'guest channel')
        def prepare(rule=None):
            op=uuid.uuid4().hex
            target=relay._command(record,'prepare-nat',operation=op,external=bool(rule),rules=rule or '')['target']
            targets.append(target)
            return op,target
        def attach(epoch,rule=None):
            op,target=prepare(rule)
            wait(lambda:host.listener(target['port'],target),'NAT listener')
            state=relay.move(record,op,epoch,target)
            assert state['connected'] and state['epoch']==epoch+1
            return target
        first=attach(0)
        with reserve() as busy:
            busy.listen(1)
            forward=busy.getsockname()[1]
            rule=f'tcp:127.0.0.1:{forward}-:8080'
            _,failed=prepare(rule)
            wait(lambda:not alive(failed),'occupied port was accepted')
            state=relay.status(record)
            assert state['connected'] and state['target']==first and state['epoch']==1
        with udp_lease() as held:
            udp=held.getsockname()[1]
            datagram=f'udp:127.0.0.1:{udp}-:5353'
            rules,dropped=forwards(dict(type='user',hostfwd=[rule,datagram,'tcp:127.0.0.1:8081-10.0.2.16:80']))
            assert rules==[rule,datagram] and dropped==1
            _,failed=prepare(';'.join(rules))
            wait(lambda:not alive(failed),'occupied UDP port accepted')
            assert relay.status(record)['target']==first
        second=attach(1,';'.join(rules))
        assert host.listener(forward,second)
        if guest:
            from test_switch_dhcp_live import acquire
            guest.wait(lambda line:line=='QEMUM_READY',90)
            acquire(guest,'eth0','10.0.2.15')
            ip=socket.gethostbyname('example.com')
            def http():
                lines=guest.run("wget -T 5 -S -O /dev/null --header='Host: example.com' http://"+ip+"/ 2>&1 || true")
                print('HTTP control',lines[:5],flush=True)
                return any('HTTP/1.' in line or 'HTTP/2 ' in line for line in lines)
            print('External numeric HTTP control',ip,flush=True)
            assert http()
            print('PASS HTTP response via literal IPv4, no guest DNS',flush=True)
        for current in (identity,second):
            counters=process_counters(current['pid'],current['created'])
            assert counters['cpu_ms']>=0 and counters['io_bytes']>=0
            assert not process_counters(current['pid'],current['created']+1)
        wait(lambda:not alive(first),'old NAT still running')
        attach(2)
        if guest:
            guest.run('ping -I eth0 -c 1 -W 2 10.0.2.2')
            assert not http()
            print('PASS isolated NAT gateway alive but numeric external target blocked',flush=True)
        wait(lambda:not alive(second),'external NAT still running')
        with reserve(forward),udp_lease(udp):pass
        third=attach(3,';'.join(rules))
        assert host.listener(forward,third)
        if guest:
            assert http()
            print('PASS external positive control after isolation',flush=True)
        try:
            with udp_lease(udp):raise AssertionError('missing UDP forward')
        except OSError as exc:
            assert exc.winerror in (10048,10013)
        attach(4)
        wait(lambda:not alive(third),'second external NAT still running')
        with reserve(forward),udp_lease(udp):pass
        print('PASS TCP+UDP conflict, incompatible guest excluded, two NAT cycles, ports released')
    finally:
        if process is not None:
            if process.poll() is None:process.kill()
            process.wait(10)
        stack.close()
        if process is None:relay.stop(record)
        wait(lambda:not alive(record),'relay cleanup')
        wait(lambda:not any(alive(t) for t in targets),'NAT cleanup')
    print('PASS: port conflict preserves route, retry, loopback forward, switch back and process cleanup')


if __name__=='__main__':
    exe=shutil.which('qemu-system-x86_64')
    if not exe or os.name!='nt' or not __debug__:raise SystemExit('Requires Windows QEMU and assertions')
    import argparse
    parser=argparse.ArgumentParser()
    parser.add_argument('--external-iso',type=Path,help='Enable guest HTTP to example.com via its IPv4 address')
    args=parser.parse_args()
    with tempfile.TemporaryDirectory(dir=ROOT/'build') as temp:exercise(Path(temp),exe,args.external_iso)

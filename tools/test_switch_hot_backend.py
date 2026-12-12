"""Stage 4A: compare direct backend replacement with a permanent QEMU hub port."""
import argparse
from contextlib import ExitStack
import gzip
import hashlib
import json
from pathlib import Path
import re
import shutil
import socket
import subprocess
import threading
import time
import uuid

from build import ROOT, compile_switch
from test_switch_dhcp import compile_fixture
from test_switch_dhcp_live import LEASE_SCRIPT, Switch, acquire, config
from test_switch_live import Guest, INIT, cpio_file, iso_boot
from vm_stand_runtime import reserve


class Qmp:
    def __init__(self, guest, port, stack):
        deadline=time.monotonic()+10
        while True:
            try:
                connection=socket.create_connection(('127.0.0.1',port),timeout=2)
                break
            except OSError:
                if guest.child.poll() is not None or time.monotonic()>=deadline:
                    raise
                time.sleep(.05)
        stack.enter_context(connection)
        self.stream=stack.enter_context(connection.makefile('rwb'))
        assert 'QMP' in json.loads(self.stream.readline())
        self.call('qmp_capabilities')

    def call(self, operation, **arguments):
        self.stream.write((json.dumps(dict(execute=operation,arguments=arguments,id=operation))+'\n').encode())
        self.stream.flush()
        while True:
            response=json.loads(self.stream.readline())
            if response.get('id')==operation:
                if 'error' in response:
                    raise RuntimeError(f'{operation}: {response["error"]}')
                return response['return']

    def network(self):
        return self.call('human-monitor-command',**{'command-line':'info network'}).splitlines()


def open_qemu(exe,root,name,network,stack,boot=None):
    with reserve() as lease:
        port=lease.getsockname()[1]
    command=[exe,'-machine','q35','-accel','tcg','-m','192','-smp','1','-nodefaults',
             '-display','none','-monitor','none','-serial','stdio','-no-reboot',
             '-qmp',f'tcp:127.0.0.1:{port},server=on,wait=off',*network]
    command+=boot if boot else ['-S']
    guest=Guest(command,root/(name+'.log'),stack,serial_chunk_delay=.03)
    return guest,Qmp(guest,port,stack)


def socket_backend(port):
    return dict(type='socket',connect=f'127.0.0.1:{port}')


def backend_cli(backend,identifier):
    options=','.join(f'{key}={("on" if value else "off") if isinstance(value,bool) else value}'
                     for key,value in backend.items() if key!='type')
    return f'{backend["type"]},id={identifier},{options}'


def direct_probe(exe,root,pairs):
    results=[]
    for index,(direction,source,target) in enumerate(pairs):
        with ExitStack() as stack:
            cli=['-netdev',backend_cli(source,'source'),
                 '-device','virtio-net-pci,id=nic0,netdev=source,mac=52:54:00:77:00:09']
            guest,qmp=open_qemu(exe,root,f'direct-{index}',cli,stack)
            before=qmp.network()
            assert any(line.startswith('nic0:') for line in before),before
            qmp.call('netdev_del',id='source')
            qmp.call('netdev_add',id='destination',**target)
            after=qmp.network()
            # A top-level netdev is present, but not attached to the NIC's peer.
            assert any(line.startswith('destination:') for line in after),after
            assert not any(line.lstrip().startswith('\\ destination:') for line in after),after
            assert any('macaddr=52:54:00:77:00:09' in line for line in after),after
            results.append(dict(direction=direction,attached=False,before=before,after=after))
    return results


def guest_identity(guest):
    return guest.run('cat /sys/class/net/eth0/address /sys/class/net/eth0/ifindex; readlink -f /sys/class/net/eth0/device')


def add_uplink(qmp,backend):
    qmp.call('netdev_add',id='uplink',**backend)
    qmp.call('netdev_add',id='branch',type='hubport',hubid=0,netdev='uplink')
    net=qmp.network()
    assert any(line.lstrip().startswith('\\ branch: uplink:') for line in net),net
    assert any('anchor: nic0:' in line and 'macaddr=52:54:00:77:00:01' in line for line in net),net


def wait_switch(switch,connected):
    deadline=time.monotonic()+3
    while True:
        state=switch.status()
        if state['ports'][0]['connected']==connected:
            return
        if time.monotonic()>=deadline:
            raise RuntimeError(f'Switch port expected connected={connected}: {state}')
        time.sleep(.05)


class FixtureRelay:
    """Keep the QEMU TCP connection while switching one framed Ethernet uplink."""
    def __init__(self,stack):
        self.listener=stack.enter_context(reserve())
        self.listener.listen(1)
        self.listener.settimeout(8)
        self.port=self.listener.getsockname()[1]
        self.gate=threading.Lock()
        self.guest=None
        self.uplink=None
        self.closed=False
        stack.callback(self.close)
        threading.Thread(target=self.read_guest,daemon=True).start()

    @staticmethod
    def frame(source):
        def exact(count):
            data=bytearray()
            while len(data)<count:
                part=source.recv(count-len(data))
                if not part:raise EOFError()
                data.extend(part)
            return data
        head=exact(4)
        length=int.from_bytes(head,'big')
        if not 14<=length<=65535:raise ValueError('Invalid Ethernet frame length')
        return head+exact(length)

    @staticmethod
    def shutdown(connection):
        if connection is not None:
            try:connection.shutdown(socket.SHUT_RDWR)
            except OSError:pass
            connection.close()

    def read_guest(self):
        try:
            guest,_=self.listener.accept()
            with self.gate:
                if self.closed:
                    self.shutdown(guest)
                    return
                self.guest=guest
            while True:
                frame=self.frame(guest)
                with self.gate:
                    if self.uplink:
                        self.uplink.sendall(frame)
        except (OSError,EOFError,ValueError):
            self.close()

    def read_uplink(self,connection):
        try:
            while True:
                frame=self.frame(connection)
                with self.gate:
                    if connection is not self.uplink:
                        return
                    if self.guest:
                        self.guest.sendall(frame)
        except (OSError,EOFError,ValueError):
            with self.gate:
                if connection is self.uplink:
                    self.uplink=None
            self.shutdown(connection)

    def select(self,port):
        connection=socket.create_connection(('127.0.0.1',port),timeout=3)
        connection.settimeout(None)
        with self.gate:
            if self.closed:
                self.shutdown(connection)
                raise RuntimeError('The guest trunk is closed.')
            previous,self.uplink=self.uplink,connection
            self.shutdown(previous)
        threading.Thread(target=self.read_uplink,args=(connection,),daemon=True).start()

    def close(self):
        with self.gate:
            self.closed=True
            self.shutdown(self.guest)
            self.shutdown(self.uplink)
            self.guest=self.uplink=None


def nat_sidecar(exe,root,stack):
    with reserve() as lease:
        port=lease.getsockname()[1]
    topology=['-netdev','user,id=nat,restrict=on',
              '-netdev','hubport,id=router,hubid=0,netdev=nat',
              '-netdev',f'socket,id=tcp,listen=127.0.0.1:{port}',
              '-netdev','hubport,id=edge,hubid=0,netdev=tcp']
    command=[exe,'-machine','none','-nodefaults','-display','none','-monitor','none','-serial','none',*topology]
    guest=Guest(command,root/'nat-sidecar.log',stack)
    return guest,port


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--iso',type=Path,required=True)
    parser.add_argument('--sha256',required=True)
    parser.add_argument('--work-dir',type=Path,required=True)
    parser.add_argument('--stdio-fixture',action='store_true')
    parser.add_argument('--relay',action='store_true',help='test the isolated persistent TCP relay')
    args=parser.parse_args()
    if args.relay and not args.stdio_fixture:
        parser.error('The relay is a test fixture and requires --stdio-fixture.')
    if args.iso.stat().st_size>128*1024*1024 or not re.fullmatch('[a-fA-F0-9]{64}',args.sha256):
        parser.error('Expected an Alpine virt ISO and its published SHA-256.')
    image=args.iso.read_bytes()
    if hashlib.sha256(image).hexdigest()!=args.sha256.lower():
        parser.error('ISO SHA-256 mismatch.')
    boot=iso_boot(image)
    exe=shutil.which('qemu-system-x86_64')
    if not exe:
        raise RuntimeError('QEMU missing.')
    root=args.work_dir.resolve()/uuid.uuid4().hex
    root.mkdir(parents=True)
    print(root,flush=True)
    (root/'vmlinuz').write_bytes(boot['vmlinuz-virt'])
    (root/'modloop').write_bytes(boot['modloop-virt'])
    overlay=cpio_file('init',INIT)+cpio_file('qemum-lease',LEASE_SCRIPT)+cpio_file('TRAILER!!!',b'',0)
    (root/'initramfs').write_bytes(boot['initramfs-virt']+gzip.compress(overlay,mtime=0))
    guest_boot=['-kernel',str(root/'vmlinuz'),'-initrd',str(root/'initramfs'),
                '-append','console=ttyS0 panic=1 net.ifnames=0',
                '-drive','if=virtio,format=raw,readonly=on,file='+str(root/'modloop')]
    output=ROOT/'build/switch-dhcpv4'
    output.mkdir(parents=True,exist_ok=True)
    fixture=compile_fixture(output) if args.stdio_fixture else None
    if not fixture:
        compile_switch(output)
    receipt=dict(qemu=subprocess.check_output([exe,'--version'],text=True).splitlines()[0],
                 iso_sha256=args.sha256.lower(),control='stdio fixture' if fixture else 'production named pipe',
                 direct=[],uplink='relay' if args.relay else 'hubport',transitions=[],passed=False)
    try:
        # The direct comparison needs only actual TCP peers; no traffic or apps are run.
        with ExitStack() as samples:
            listeners=[samples.enter_context(reserve()) for _ in range(2)]
            for listener in listeners:listener.listen(5)
            first,second=[socket_backend(listener.getsockname()[1]) for listener in listeners]
            nat=dict(type='user',restrict=True)
            receipt['direct']=direct_probe(exe,root,[('A to B',first,second),('B to NAT',second,nat),('NAT to A',nat,first)])
        with ExitStack() as stack:
            network='1'*32
            a=Switch(root/'a','switch',config('2'*32,network,'50'),'a10;a30',stack,fixture)
            b=Switch(root/'b','switch',config('3'*32,network,'60'),'a10;a30',stack,fixture)
            first,second=[socket_backend(switch.ports[0]) for switch in (a,b)]
            if args.relay:
                relay=FixtureRelay(stack)
                relay.select(a.ports[0])
                cli=['-netdev',backend_cli(socket_backend(relay.port),'anchor')]
            else:
                cli=['-netdev','hubport,id=anchor,hubid=0']
            cli+=['-device','virtio-net-pci,id=nic0,netdev=anchor,mac=52:54:00:77:00:01']
            guest,qmp=open_qemu(exe,root,'hot-guest',cli,stack,guest_boot)
            pid=guest.child.pid
            a.authorize(0,guest)
            b.authorize(0,guest)
            if args.relay:
                nat_guest,nat_port=nat_sidecar(exe,root,stack)
            else:
                add_uplink(qmp,first)
            guest.wait(lambda line:line=='QEMUM_READY',90)
            acquire(guest,'eth0','10.38.1.50')
            initial=guest_identity(guest)
            assert '52:54:00:77:00:01' in initial,initial
            for direction,backend,address,old,target in [
                ('A to B',second,'10.38.1.60',a,b),('B to NAT',nat,'10.0.2.15',b,None),
                ('NAT to A',first,'10.38.1.50',None,a)
            ]:
                started=time.monotonic()
                if args.relay:
                    relay.select(nat_port if target is None else target.ports[0])
                    if old:
                        wait_switch(old,False)
                else:
                    qmp.call('netdev_del',id='branch')
                    qmp.call('netdev_del',id='uplink')
                    if old:
                        wait_switch(old,False)
                    add_uplink(qmp,backend)
                if target:
                    wait_switch(target,True)
                guest.run('ip -4 addr flush dev eth0 scope global')
                acquire(guest,'eth0',address)
                elapsed=round(time.monotonic()-started,2)
                if direction=='B to NAT':
                    guest.run('ping -c 1 -W 2 10.0.2.2')
                assert qmp.call('query-status')['status']=='running' and guest.child.pid==pid
                assert guest_identity(guest)==initial
                receipt['transitions'].append(dict(direction=direction,address=address,
                    switch_and_dhcp_seconds=elapsed,guest_identity=initial,nat_gateway_ping=(direction=='B to NAT')))
                print(receipt['transitions'][-1],flush=True)
        receipt['passed']=True
    except Exception as error:
        receipt.update(error_type=type(error).__name__,error=str(error))
        raise
    finally:
        (root/'results.json').write_text(json.dumps(receipt,indent=2),encoding='utf-8')
        print(json.dumps(receipt,ensure_ascii=False),flush=True)


if __name__=='__main__':
    main()

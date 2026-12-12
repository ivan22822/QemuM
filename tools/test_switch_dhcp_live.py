"""Acceptance of QemuM DHCPv4 with disposable Alpine/QEMU guests."""
import argparse
from contextlib import ExitStack
import gzip
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import time
import uuid

from build import ROOT, compile_switch
from test_switch_dhcp import compile_fixture
from test_switch_live import Guest, INIT, cpio_file, iso_boot
from test_switch_vlan_live import qmp_running
from vm_runtime import ProcessWatcher
from vm_stand_ipv4 import switch_dhcp_config
from vm_stand_runtime import reserve
from vm_switch import Manager


LEASE_SCRIPT = b'''#!/bin/sh
set -eu
if [ "$1" = bound ] || [ "$1" = renew ]; then
    ip -4 addr flush dev "$interface" scope global
    ip addr add "$ip/24" dev "$interface"
    if [ -n "${router:-}" ]; then
        ip route replace default via "${router%% *}" dev "$interface"
    fi
    printf '%s %s\n' "$1" "$ip" >> "/tmp/lease-$interface"
fi
'''


def config(stand, network, reserved):
    mac = '52:54:00:77:00:01'

    def scope(index, reservation=None):
        prefix = f'10.38.{index}.'
        value = dict(mode='dhcp', subnet=prefix+'0/24',server=prefix+'1',
                     pool_start=prefix+'10',pool_end=prefix+'19')
        if reservation:
            value.update(mode='dhcp-reserved',reservations=[dict(mac=mac,ip=prefix+reservation)])
        return value

    return switch_dhcp_config(stand,dict(id=network,segments=[
        dict(vlan=10,ipv4=scope(1,reserved)),dict(vlan=20,ipv4=scope(2)),dict(vlan=30,ipv4=dict(mode='manual'))]))


class Switch:
    def __init__(self, root, filename, dhcp, policies, stack, fixture):
        root.mkdir(parents=True,exist_ok=True)
        self.root=root
        self.network=uuid.uuid4().hex
        with ExitStack() as reservations:
            self.ports=[reservations.enter_context(reserve()).getsockname()[1] for _ in policies.split(';')]
        if fixture:
            folder=root/'stand-runtime/active'
            folder.mkdir(parents=True,exist_ok=True)
            marker=folder/(uuid.uuid4().hex+'.lock')
            marker.with_suffix('.lock.dhcp.json').write_text(json.dumps(dhcp),encoding='utf-8')
            self.fixture=Guest([str(fixture),str(marker),','.join(map(str,self.ports)),policies,'10,20,30'],
                               root/(filename+'.log'),stack)
            self.read()
        else:
            self.fixture=None
            self.manager=Manager(root,ROOT/'build/switch-dhcpv4/QemuM.Switch.exe')
            self.record=self.manager.start(self.network,self.ports,vlan_ports=policies,vlan_segments=[10,20,30],dhcp=dhcp)
            stack.callback(self.manager.stop,self.record)

    def read(self):
        return json.loads(self.fixture.wait(lambda line:line.startswith('{'),5)[-1])

    def send(self,message):
        self.fixture.child.stdin.write((message+'\n').encode())
        self.fixture.child.stdin.flush()
        return self.read()

    def authorize(self,index,guest):
        if self.fixture:
            return
        self.manager.authorize(self.record,index,process_identity(guest))

    def status(self):
        return self.send('status') if self.fixture else self.manager.status(self.record)

    def move(self,index,target,guest):
        for _ in range(20):
            current=self.status()['ports'][index]
            old,epoch=current['access_vlan'],current['vlan_epoch']
            if self.fixture:
                result=self.send(f'move {index} {epoch} {old} {target}')['move']
            else:
                result=self.manager.move_access(self.record,index,epoch,old,target,process_identity(guest))
            if result in ('applied','already-applied'):
                return
            assert result=='busy',result
            time.sleep(.05)
        raise AssertionError('Access port stayed busy')


def process_identity(guest):
    watcher=ProcessWatcher(guest.child.pid)
    try:
        return dict(pid=guest.child.pid,created=watcher.creation_time)
    finally:
        watcher.close()


def launch(exe,root,switch,index,name,stack,*,nat=False,mac=1):
    with reserve() as lease:
        qmp=lease.getsockname()[1]
    command=[exe,'-accel','tcg','-m','192','-smp','1','-nodefaults','-display','none','-monitor','none',
             '-serial','stdio','-no-reboot','-kernel',str(root/'vmlinuz'),'-initrd',str(root/'initramfs'),
             '-append','console=ttyS0 panic=1 net.ifnames=0','-qmp',f'tcp:127.0.0.1:{qmp},server=on,wait=off',
             '-netdev',f'socket,id=lan,connect=127.0.0.1:{switch.ports[index]}',
             '-device',f'virtio-net-pci,netdev=lan,mac=52:54:00:77:00:{mac:02x}']
    if nat:
        command+=['-netdev','user,id=nat,restrict=on','-device','virtio-net-pci,netdev=nat,mac=52:54:00:77:01:01']
    command+=['-drive','if=virtio,format=raw,readonly=on,file='+str(root/'modloop')]
    guest=Guest(command,root/(name+'.log'),stack,serial_chunk_delay=.03)
    switch.authorize(index,guest)
    return guest,qmp


def acquire(guest,iface,expected,*,stay=False):
    mode='' if stay else '-q'
    guest.run(f'ip link set {iface} up && udhcpc -i {iface} -p /tmp/dhcp-{iface}.pid -s /qemum-lease -n {mode} -T 1 -t 5')
    guest.run(f'ip -4 addr show dev {iface} | grep -Fq {expected}/24')


def wait_renewal(guest,iface,expected):
    guest.run(f'kill -USR1 $(cat /tmp/dhcp-{iface}.pid)')
    guest.run(f"for n in 1 2 3 4 5; do grep -q 'renew {expected}' /tmp/lease-{iface} && break; sleep 1; done; grep -q 'renew {expected}' /tmp/lease-{iface}")


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--live',action='store_true')
    parser.add_argument('--stdio-fixture',action='store_true')
    parser.add_argument('--iso',type=Path,required=True)
    parser.add_argument('--sha256',required=True)
    parser.add_argument('--work-dir',type=Path,default=ROOT/'build/dhcp-live')
    args=parser.parse_args()
    if not args.live or not re.fullmatch('[a-fA-F0-9]{64}',args.sha256):
        parser.error('Pass --live and the published ISO SHA-256.')
    if args.iso.stat().st_size>128*1024*1024:
        parser.error('ISO exceeds fixture limit.')
    source=args.iso.read_bytes()
    if hashlib.sha256(source).hexdigest()!=args.sha256.lower():
        parser.error('ISO SHA-256 mismatch.')
    boot=iso_boot(source)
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
    output=ROOT/'build/switch-dhcpv4'
    output.mkdir(parents=True,exist_ok=True)
    fixture=compile_fixture(output) if args.stdio_fixture else None
    if not fixture:
        compile_switch(output)
    receipt=dict(qemu=subprocess.check_output([exe,'--version'],text=True).splitlines()[0],
                 iso_sha256=args.sha256.lower(),control='stdio fixture' if fixture else 'production named pipe',
                 checks=[],passed=False)
    checks=receipt['checks']
    try:
        network='1'*32
        first=config('2'*32,network,'50')
        second=config('3'*32,network,'60')
        with ExitStack() as stack:
            a=Switch(root/'a','switch',first,'a10;a30',stack,fixture)
            b=Switch(root/'b','switch',second,'a10;a20',stack,fixture)
            client,qmp=launch(exe,root,a,0,'client',stack,nat=True)
            neighbor,_=launch(exe,root,a,1,'neighbor',stack,mac=2)
            isolated,_=launch(exe,root,b,0,'second-stand',stack)
            for guest in (client,neighbor,isolated):
                guest.wait(lambda line:line=='QEMUM_READY',90)
            acquire(client,'eth1','10.0.2.15')
            # Restricted user networking keeps the fixture offline. Set its
            # reference route locally so the LAN's DHCP client can be tested against it.
            client.run('ip route replace default via 10.0.2.2 dev eth1')
            acquire(client,'eth0','10.38.1.50',stay=True)
            client.run("ip route get 198.51.100.1 | grep -q 'via 10.0.2.2 dev eth1'")
            checks.append('Reserved address acquired without replacing the separate NAT default route')
            acquire(isolated,'eth0','10.38.1.60')
            neighbor.run('ip link set eth0 up && ! udhcpc -i eth0 -s /qemum-lease -n -q -T 1 -t 2')
            neighbor.run('test ! -f /tmp/lease-eth0')
            checks.append('Two stands use independent reservations; no offer in the adjacent manual VLAN')
            wait_renewal(client,'eth0','10.38.1.50')
            checks.append('Running guest renews the lease on demand')
            a.move(0,20,client)
            client.run("sleep 5; ip -4 addr show dev eth0 | grep -q 'inet 10.38.1.50/24'")
            client.run('kill -TERM $(cat /tmp/dhcp-eth0.pid) && ip -4 addr flush dev eth0 scope global')
            acquire(client,'eth0','10.38.2.10')
            checks.append('After Access move BusyBox kept old address for five seconds; explicit guest renewal acquired VLAN 20 address')
            client.run("ip route get 198.51.100.1 | grep -q 'via 10.0.2.2 dev eth1'")
            assert qmp_running(qmp) and a.status()['ports'][0]['access_vlan']==20
            checks.append('Same QEMU stayed running and kept the NAT default route after Access move')
        with ExitStack() as stack:
            a=Switch(root/'a','switch-restart',first,'a10;a30',stack,fixture)
            assert any(row['vlan']==10 and row['leased']==1 for row in a.status()['dhcp_leases'])
            client,_=launch(exe,root,a,0,'client-after-restart',stack)
            client.wait(lambda line:line=='QEMUM_READY',90)
            acquire(client,'eth0','10.38.1.50')
            checks.append('Switch restores lease before boot; guest receives its reserved address after restart')
        receipt['passed']=True
    except Exception as error:
        receipt['error_type']=type(error).__name__
        receipt['error']=str(error)
        raise
    finally:
        (root/'results.json').write_text(json.dumps(receipt,indent=2),encoding='utf-8')
        print(json.dumps(receipt,ensure_ascii=False),flush=True)


if __name__=='__main__':
    main()

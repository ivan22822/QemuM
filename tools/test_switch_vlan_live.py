"""Opt-in VLAN acceptance on four disposable Alpine/TCG guests."""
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
import uuid

from test_switch_live import Guest, INIT, cpio_file, iso_boot
from build import ROOT, compiler
from vm_runtime import ProcessWatcher
from vm_stand_plan import switch_vlan_ports, upgrade
from vm_stand_runtime import Runtime, fingerprint, reserve
from vm_stands import Store, create
from vm_switch import Manager


def qmp_running(port):
    with socket.create_connection(('127.0.0.1', port), timeout=5) as control, control.makefile('rwb') as stream:
        if 'QMP' not in json.loads(stream.readline()):
            raise RuntimeError('Missing QMP greeting')
        for command in ('qmp_capabilities', 'query-status'):
            stream.write((json.dumps({'execute': command, 'id': command}) + '\n').encode())
            stream.flush()
            while True:
                answer = json.loads(stream.readline())
                if answer.get('id') == command:
                    break
            if 'return' not in answer:
                raise RuntimeError('QMP command failed: ' + command)
        return answer['return'].get('status') == 'running'


class StdioFixture:
    def __init__(self, ports, policies, log, stack):
        exe = ROOT / 'build' / 'VlanTestHost.exe'
        sources = [ROOT / 'src' / 'switch' / name for name in ('LocalSwitch.cs', 'WindowsPeer.cs', 'SwitchService.cs')]
        subprocess.run([compiler(), '/nologo', '/target:exe', '/platform:x64', '/main:VlanTestHost',
                        '/reference:System.Web.Extensions.dll', '/out:' + str(exe), *map(str, sources),
                        str(ROOT / 'tests' / 'switch' / 'VlanTestHost.cs')], check=True)
        self.process = Guest([str(exe), ','.join(map(str, ports)), policies], log, stack)
        self.read()

    def read(self):
        return json.loads(self.process.wait(lambda line: line.startswith('{'), 5)[-1])

    def send(self):
        self.process.child.stdin.write(b'status\n')
        self.process.child.stdin.flush()
        return self.read()

    def authorize(self, record, index, identity):
        # This isolated transport fixture does not exercise production owner checks.
        pass

    def status(self, record):
        return self.send()


class LiveHost:
    def __init__(self, manager, identities):
        self.manager,self.identities=manager,identities

    def switch_manager(self):return self.manager
    def config(self,name):return {}
    def config_hash(self,name):return name
    def identity(self,name,data):return self.identities[name]


def hot_access(root, manager, record, group, guests, identities, qmp_ports):
    names=list(identities)
    row=upgrade(create('Live VLAN fixture',names))
    group=dict(group,id=record['network_id'],name='VLAN fixture')
    row.update(schema_version=5,multicast=[],switches=[group])
    runtime=Runtime(root,LiveHost(manager,identities))
    row=Store(root).save(row,0)
    journal=dict(topology=fingerprint(row),switches={group['id']:record},
                 owned={name:dict(identity=pid,config_hash=name) for name,pid in identities.items()})
    runtime._journal(row['id'],journal)
    initial_mac=guests[0].run('cat /sys/class/net/eth0/address')
    initial_pids=[guest.child.pid for guest in guests]
    interfaces=[(0,'eth0'),(1,'eth0'),(2,'eth0'),(3,'eth0.10'),(3,'eth0.20')]
    try:
        for index,other in [(1,3),(0,2)]:
            row=runtime.move_vlan(row['id'],row['revision'],group['id'],names[0],'lan',group['segments'][index]['id'])
            if Store(root).read(row['id'])!=row:
                raise AssertionError('New VLAN assignment did not persist')
            for guest,iface in interfaces:
                guests[guest].run(f'ip neigh flush dev {iface}')
            guests[0].run(f'ping -I eth0 -c 2 -W 2 192.0.2.{other}')
            if not any('lladdr' in line for line in guests[0].run(f'ip neigh show 192.0.2.{other} dev eth0')):
                raise AssertionError('New peer did not resolve on the moved port')
            blocked=2 if other==3 else 3
            guests[0].run(f'! ping -I eth0 -c 2 -W 2 192.0.2.{blocked}')
            if any('lladdr' in line for line in guests[0].run(f'ip neigh show 192.0.2.{blocked} dev eth0')):
                raise AssertionError('Old segment still resolves on the moved port')
            guests[1].run('ping -I eth0 -c 2 -W 2 192.0.2.10')
            actual_mac=guests[0].run('cat /sys/class/net/eth0/address')
            initial_address=[line for line in initial_mac if line.startswith('52:54:')]
            if [line for line in actual_mac if line.startswith('52:54:')]!=initial_address or not initial_address:
                raise AssertionError('Guest MAC changed')
            if [guest.child.pid for guest in guests]!=initial_pids or not all(qmp_running(port) for port in qmp_ports):
                raise AssertionError('Guest QEMU changed or stopped')
            if manager.status(record)['ports'][0]['access_vlan']!=group['segments'][index]['vlan']:
                raise AssertionError('Runtime Access VLAN differs from persisted policy')
    finally:
        runtime.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--live', action='store_true')
    parser.add_argument('--move', action='store_true', help='also validate live migration via the production switch')
    parser.add_argument('--stdio-fixture', action='store_true', help='test guarded frame transport when named pipes are unavailable')
    parser.add_argument('--work-dir', type=Path, default=ROOT / 'build' / 'vlan-live')
    parser.add_argument('--iso', type=Path, required=True)
    parser.add_argument('--sha256', required=True)
    args = parser.parse_args()
    if not args.live or not re.fullmatch('[a-fA-F0-9]{64}', args.sha256):
        parser.error('explicit --live and a published ISO SHA256 are required')
    if args.move and args.stdio_fixture:
        parser.error('--move requires the production switch service')
    if args.iso.stat().st_size > 128 * 1024 * 1024:
        raise ValueError('ISO exceeds fixture limit')
    source = args.iso.read_bytes()
    if hashlib.sha256(source).hexdigest() != args.sha256.lower():
        raise ValueError('ISO SHA256 mismatch')
    boot = iso_boot(source)
    qemu = shutil.which('qemu-system-x86_64')
    if not qemu:
        raise RuntimeError('QEMU not on PATH')
    root = args.work_dir.resolve() / uuid.uuid4().hex
    root.mkdir(parents=True)
    kernel, initrd, modules = (root / name for name in ('vmlinuz', 'initramfs', 'modloop'))
    kernel.write_bytes(boot['vmlinuz-virt'])
    initrd.write_bytes(boot['initramfs-virt'] + gzip.compress(cpio_file('init', INIT) + cpio_file('TRAILER!!!', b'', 0), mtime=0))
    modules.write_bytes(boot['modloop-virt'])
    ids = ['a' * 32, 'b' * 32]
    group = {
        'segments': [{'id': key, 'name': str(vlan), 'vlan': vlan} for key, vlan in zip(ids, (10, 20))],
        'members': [{'mode': 'access', 'segments': [ids[i]]} for i in (0, 0, 1)]
                   + [{'mode': 'trunk', 'segments': ids}],
    }
    names=['fixture-'+str(i) for i in range(1,5)]
    for name,end in zip(names,group['members']):
        end.update(vm=name,nic='lan')
    receipt = {'qemu': subprocess.check_output([qemu, '--version'], text=True).splitlines()[0],
               'iso_sha256': args.sha256.lower(), 'accelerator': 'tcg', 'checks': []}
    try:
        with ExitStack() as stack:
            with ExitStack() as reservations:
                endpoints = [reservations.enter_context(reserve()).getsockname()[1] for _ in range(8)]
            policies = switch_vlan_ports(group)
            if args.stdio_fixture:
                manager = StdioFixture(endpoints[:4], policies, root / 'switch.log', stack)
                record = None
                receipt['control'] = 'test stdio host, ownership checks disabled for this fixture'
            else:
                manager = Manager(root, ROOT / 'build' / 'app' / 'QemuM.Switch.exe')
                record = manager.start(uuid.uuid4().hex, endpoints[:4], vlan_ports=policies, vlan_segments=[10,20])
                stack.callback(manager.stop, record)
                receipt['control'] = 'production named pipe'
            guests = []
            identities = {}
            for index, (lan, qmp) in enumerate(zip(endpoints[:4], endpoints[4:]), 1):
                command = [qemu, '-accel', 'tcg', '-m', '192', '-smp', '1', '-nodefaults', '-display', 'none',
                           '-monitor', 'none', '-serial', 'stdio', '-no-reboot', '-kernel', str(kernel), '-initrd', str(initrd),
                           '-append', 'console=ttyS0 panic=1 net.ifnames=0', '-qmp', f'tcp:127.0.0.1:{qmp},server=on,wait=off',
                           '-netdev', f'socket,id=lan,connect=127.0.0.1:{lan}',
                           '-device', f'virtio-net-pci,netdev=lan,mac=52:54:00:77:00:0{index}',
                           '-drive', 'if=virtio,format=raw,readonly=on,file=' + str(modules)]
                guest = Guest(command, root / f'guest-{index}.log', stack)
                guests.append(guest)
                watcher = ProcessWatcher(guest.child.pid)
                try:
                    identity={'pid': guest.child.pid, 'created': watcher.creation_time}
                    manager.authorize(record, index - 1, identity)
                    identities[names[index-1]]=identity
                finally:
                    watcher.close()
            for guest in guests:
                guest.wait(lambda line: line == 'QEMUM_READY', 90)
            if not all(qmp_running(port) for port in endpoints[4:]):
                raise AssertionError('Expected every private QEMU to be running')
            if not all(port['connected'] for port in manager.status(record)['ports']):
                raise AssertionError('Expected every switch port to be connected')
            receipt['checks'].append('QMP running and switch transports connected')
            for index, guest in enumerate(guests[:3], 1):
                guest.run(f'ip link set eth0 up && ip addr add 192.0.2.{index}/24 dev eth0')
            guests[3].run('modprobe 8021q && ip link set eth0 up')
            for vlan, address in [(10, 10), (20, 20)]:
                guests[3].run(f'ip link add link eth0 name eth0.{vlan} type vlan id {vlan} && ip link set eth0.{vlan} up && ip addr add 192.0.2.{address}/24 dev eth0.{vlan}')
            guests[3].run('echo 0 > /proc/sys/net/ipv4/ip_forward && ip route add 192.0.2.3/32 dev eth0.20')
            if args.move:
                hot_access(root,manager,record,group,guests,identities,endpoints[4:])
                receipt['checks'].append('Production hot Access moves both ways with stable PID/MAC, preserved peer traffic and persisted VLAN')
            else:
                good = [(0, 'eth0', 2), (1, 'eth0', 1), (0, 'eth0', 10), (3, 'eth0.10', 1), (2, 'eth0', 20), (3, 'eth0.20', 3)]
                for index, iface, peer in good:
                    guests[index].run(f'ping -I {iface} -c 2 -W 2 192.0.2.{peer}')
                    neighbors = guests[index].run(f'ip neigh show 192.0.2.{peer} dev {iface}')
                    if not any('lladdr 52:54:00:77:00:' in line for line in neighbors):
                        raise AssertionError(f'No guest ARP entry for {peer} on {iface}')
                receipt['checks'].append('Guest IPv4 and ARP in both VLANs, including tagged trunk traffic')
                for index, iface, peer in [(0, 'eth0', 3), (2, 'eth0', 1), (3, 'eth0.10', 3), (3, 'eth0.20', 1)]:
                    guests[index].run(f'! ping -I {iface} -c 2 -W 2 192.0.2.{peer}')
                    neighbors = guests[index].run(f'ip neigh show 192.0.2.{peer} dev {iface}')
                    if any('lladdr' in line for line in neighbors):
                        raise AssertionError(f'Cross-VLAN ARP learned {peer} on {iface}')
                receipt['checks'].append('No cross-VLAN guest IPv4 or ARP resolution')
            receipt['passed'] = True
    finally:
        (root / 'results.json').write_text(json.dumps(receipt, indent=2), encoding='utf-8')
        print(json.dumps(receipt, ensure_ascii=False))
        print(root / 'results.json')


if __name__ == '__main__':
    main()

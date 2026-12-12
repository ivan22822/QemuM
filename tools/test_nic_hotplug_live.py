"""Opt-in 5A probe. Three disposable Alpine guests, two private QemuM switches."""
import argparse
from contextlib import ExitStack
import gzip
from hashlib import sha256
import json
from pathlib import Path
import platform
import shutil
import socket
import select
import threading
import subprocess
import tempfile
import time
import uuid

from test_switch_live import ROOT, Guest, INIT, Manager, ProcessWatcher, cpio_file, iso_boot, reserve
import os
from test_switch_dhcp_live import process_identity
from test_stand_hot_live import SHA

MAC = '52:54:00:77:05:04'


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


class Monitor:
    """One reader retains events even when they precede the matching reply."""
    def __init__(self, listener, stack, report, *, accepted=None):
        self.sock = accepted if accepted is not None else stack.enter_context(listener.accept()[0])
        self.stream = stack.enter_context(self.sock.makefile('rb'))
        self.log = report['qmp'] = []
        self.events = []
        require('QMP' in self.read(time.monotonic()+10), 'QMP greeting')
        self.call('qmp_capabilities')

    def read(self, deadline):
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError('QMP deadline')
        self.sock.settimeout(remaining)
        msg = json.loads(self.stream.readline(8 << 20))
        if 'event' in msg:
            self.events.append(msg)
            self.log.append(msg)
        return msg

    def call(self, cmd, **args):
        req = dict(execute=cmd, arguments=args, id=uuid.uuid4().hex)
        self.log.append(dict(request=req, time=time.time()))
        self.sock.sendall(json.dumps(req).encode()+b'\n')
        deadline = time.monotonic()+10
        while True:
            msg = self.read(deadline)
            if 'event' in msg:
                continue
            require(msg.get('id') == req['id'], 'unexpected QMP reply')
            self.log.append(dict(reply=msg, time=time.time()))
            if 'error' in msg:
                raise RuntimeError(str(msg['error']))
            return msg['return']

    def deleted(self, device, start):
        deadline = time.monotonic()+12
        while True:
            for event in self.events[start:]:
                if event.get('data', {}).get('device') != device:
                    continue
                if event['event'] == 'DEVICE_DELETED':
                    return
                if event['event'] == 'DEVICE_UNPLUG_GUEST_ERROR':
                    raise RuntimeError('guest refused removal')
            self.read(deadline)

    def network(self):
        return self.call('human-monitor-command', **{'command-line':'info network'})

    def devices(self):
        return {x['name'] for x in self.call('qom-list', path='/machine/peripheral')}


def free_slot(bus, devices, port):
    # Only an explicitly prepared root port in the controlled q35 fixture.
    matches = [d for d in bus[0]['devices'] if d['qdev_id']==port and 'pci_bridge' in d]
    return port in devices and len(matches)==1 and not matches[0]['pci_bridge'].get('devices')


def removal_state(q, dev, net, start, owner_matches):
    """Observe only. An absent event alone never authorizes backend deletion."""
    if not owner_matches:
        return 'stale'
    present = dev in q.devices()
    vacant = free_slot(q.call('query-pci'), q.devices(), 'rp1')
    network = q.network()
    events = {e['event'] for e in q.events[start:] if e.get('data',{}).get('device') == dev}
    if 'DEVICE_UNPLUG_GUEST_ERROR' in events:
        return 'refused'
    if net+':' not in network:
        return 'unknown'
    if present or not vacant or MAC.lower() in network.lower():
        return 'pending'
    return 'deleted' if 'DEVICE_DELETED' in events else 'absent'


def verify_admission(peer, operation):
    # LocalSwitch.Reserve sends a zero prefix and Guid.ToByteArray() before Ethernet.
    expected = bytes(4) + uuid.UUID(hex=operation).bytes_le
    proof = bytearray()
    while len(proof) < len(expected):
        chunk = peer.recv(len(expected) - len(proof))
        require(chunk, 'relay-admission-truncated')
        proof.extend(chunk)
    require(proof == expected, 'relay-admission-mismatch')


def forward(peer, client, stop):
    # The peer end stays connected across unplug. Preserve QEMU packet boundaries.
    def packet(src):
        def exact(n):
            data = bytearray()
            while len(data)<n:
                chunk = src.recv(n-len(data))
                if not chunk:
                    raise EOFError
                data.extend(chunk)
            return data
        header = exact(4)
        size = int.from_bytes(header,'big')
        require(0<size<=65536,'bad frame')
        return header+exact(size)
    try:
        while not stop.is_set():
            ready,_,_ = select.select([peer,client],[],[],0.1)
            for src in ready:
                (client if src is peer else peer).sendall(packet(src))
    except (EOFError, OSError):
        return


# Run in the disposable initramfs only. Keep the primary ping alive across both cycles.
SCRIPT = b"""#!/bin/sh
set -eu
case "$1" in
base)
  ip link set eth0 up
  ip addr add "$2/24" dev eth0
  uname -a
  ;;
start)
  ping -I eth0 -c 2 -W 2 10.51.1.70
  if ping -I eth0 -c 1 -W 1 10.51.2.70; then exit 1; fi
  ping -I eth0 10.51.1.70 >/tmp/flow 2>&1 &
  echo $! >/tmp/flow.pid
  ;;
add)
  for n in $(seq 1 60); do
    for p in /sys/class/net/*; do
      if [ "$(cat "$p/address")" = "$2" ]; then
        dev=${p##*/}
        ip link set "$dev" up
        ip addr add 10.51.2.50/24 dev "$dev"
        test "$(basename "$(readlink -f "$p/device/driver")")" = virtio_net
        for k in $(seq 1 30); do
          [ "$(cat "$p/carrier")" = 1 ] && break
          sleep 0.1
        done
        ip route
        ping -I "$dev" -c 2 -W 2 10.51.2.70
        test "$(cat "$p/carrier")" = 1
        if ping -I "$dev" -c 1 -W 1 10.51.1.70; then exit 1; fi
        exit 0
      fi
    done
    sleep 0.1
  done
  exit 1
  ;;
gone)
  for n in $(seq 1 60); do
    if ! grep -q "$2" /sys/class/net/*/address && ! ip route | grep -q 10.51.2.; then exit 0; fi
    sleep 0.1
  done
  exit 1
  ;;
state)
  ip addr
  ip route
  for p in /sys/class/net/*; do
    [ -e "$p/device" ] || continue
    echo NIC "$p" "$(cat "$p/address")" "$(readlink -f "$p/device")" "$(readlink -f "$p/device/driver")"
  done
  kill -0 "$(cat /tmp/flow.pid)"
  cat /tmp/flow
  ;;
esac
"""


def preflight(q, dev, net, mac):
    devices = q.devices()
    network = q.network()
    if dev in devices or net + ':' in network:
        return 'duplicate-id'
    if mac.lower() in network.lower():
        return 'duplicate-mac'
    if not free_slot(q.call('query-pci'), devices, 'rp1'):
        return 'no-slot'
    return 'ready'


def faults(q, bare, manager, switches, relay, ports, report, stack):
    checks = report['fault_checks'] = []
    def passed(label):
        checks.append(label)
        print(label, 'PASS', flush=True)

    before = bare.devices(), bare.network()
    require(preflight(bare,'extra','trial',MAC)=='no-slot','unprepared machine accepted')
    require(before==(bare.devices(),bare.network()),'unprepared guest changed')
    passed('no-slot')
    original = q.devices(), q.network()
    for dev,net,mac,reason in [('primary','trial',MAC,'duplicate-id'),
                               ('extra','lan',MAC,'duplicate-id'),
                               ('extra','trial','52:54:00:77:05:01','duplicate-mac')]:
        require(preflight(q,dev,net,mac)==reason,reason)
    require(original==(q.devices(),q.network()),'preflight changed network')
    passed('duplicate-id-and-mac')
    require(preflight(q,'extra','trial',MAC)=='ready','missing prepared slot')
    op = uuid.uuid4().hex
    if switches:
        b = switches[1]
        manager.claim(b,1,relay,op)
        from vm_switch import SwitchError
        try:
            manager.claim(b,1,relay,uuid.uuid4().hex)
        except SwitchError as error:
            require('port-busy' in str(error),str(error))
        else:
            raise RuntimeError('busy port accepted')
        require(manager.status(b)['ports'][1]['claim']==op,'reservation replaced')
        passed('busy-port')
        peer = stack.enter_context(socket.create_connection(('127.0.0.1',ports[3]),5))
        verify_admission(peer,op)
    listener = stack.enter_context(reserve())
    listener.listen(1)
    listener.settimeout(5)
    q.call('netdev_add',type='stream',id='trial',server=False,
           addr=dict(type='inet',host='127.0.0.1',port=str(listener.getsockname()[1])))
    client = stack.enter_context(listener.accept()[0])
    require('trial:' in q.network(),'missing trial backend')
    try:
        q.call('device_add',driver='virtio-net-pci',id='extra',netdev='trial',mac=MAC,bus='missing5a')
    except RuntimeError as err:
        require('missing5a' in str(err),'unexpected rejection: '+str(err))
        report['expected_error'] = str(err)
    else:
        raise RuntimeError('nonexistent bus accepted')
    # Only an explicit rejection plus an unchanged device set permits rollback.
    require(q.devices()==original[0] and MAC.lower() not in q.network().lower(),'uncertain device')
    require(free_slot(q.call('query-pci'),q.devices(),'rp1'),'slot occupied')
    q.call('netdev_del',id='trial')
    require(original==(q.devices(),q.network()),'backend leaked')
    client.close()
    listener.close()
    if switches:
        peer.close()
        manager.claim(b,1,relay,op,release=True)
        port = manager.status(b)['ports'][1]
        require(not port['connected'] and not port['claim'],'reservation leaked')
        new_op = uuid.uuid4().hex
        manager.claim(b,1,relay,new_op)
        manager.claim(b,1,relay,new_op,release=True)
        passed('port-reusable')
    passed('device-add-rollback')


def run(root, work, report, stack):
    iso = (Path.home()/'Downloads/alpine-virt-3.24.3-x86_64.iso').read_bytes()
    require(sha256(iso).hexdigest() == SHA, 'unexpected Alpine image')
    boot = iso_boot(iso)
    overlay = cpio_file('init', INIT)+cpio_file('probe', SCRIPT)+cpio_file('TRAILER!!!', b'', 0)
    (work/'initrd').write_bytes(boot['initramfs-virt']+gzip.compress(overlay, mtime=0))
    (work/'kernel').write_bytes(boot['vmlinuz-virt'])
    (work/'modules').write_bytes(boot['modloop-virt'])
    exe = shutil.which('qemu-system-x86_64')
    helper = ROOT/'build/app/QemuM.Switch.exe'
    if not report['direct']:
        from build import compile_switch
        compile_switch(root/'helper')
        helper = root/'helper/QemuM.Switch.exe'
    report.update(host=platform.platform(), alpine='virt 3.24.3', iso_sha256=SHA,
                  qemu=subprocess.check_output([exe,'--version'], timeout=5, text=True).splitlines()[0],
                  firmware='QEMU default BIOS, kernel/initrd', hashes={
                      str(f):sha256(f.read_bytes()).hexdigest() for f in
                      [Path(__file__), helper, ROOT/'src/backend/vm_switch.py', Path(exe)]})
    listener = stack.enter_context(reserve())
    listener.listen(1)
    listener.settimeout(15)
    with ExitStack() as leases:
        ports = [leases.enter_context(reserve()).getsockname()[1] for _ in range(4)]
    manager = Manager(root, helper)
    switches = []
    direct = report['direct']
    for i in ([] if direct else [0,2]):
        record = manager.start(uuid.uuid4().hex, ports[i:i+2])
        stack.callback(manager.stop, record)
        switches.append(record)
    guests = [None]*3
    report['commands'] = []
    for i in ([1,2,0] if direct else range(3)):
        endpoint = ('listen' if direct and i else 'connect')+'=127.0.0.1:'+str(ports[{1:0,2:3}.get(i,i) if direct else i])
        name = root.name+'-'+str(i)
        cmd = [exe,'-name',name,'-machine','q35,accel=tcg','-m','192','-nodefaults',
               '-display','none','-monitor','none','-serial','stdio','-no-reboot',
               '-kernel',str(work/'kernel'),'-initrd',str(work/'initrd'),'-append','console=ttyS0 panic=1',
               '-drive','if=virtio,format=raw,readonly=on,file='+str(work/'modules'),
               '-netdev','socket,id=lan,'+endpoint,
               '-device',f'virtio-net-pci,id=primary,netdev=lan,mac=52:54:00:77:05:0{i+1}']
        if direct and i == 2:
            cmd[cmd.index('-netdev')+1] = 'socket,id=lan,listen=127.0.0.1:'+str(ports[2])
        if i == 0:
            cmd += ['-device','pcie-root-port,id=rp1,chassis=1,slot=1',
                    '-qmp','tcp:127.0.0.1:'+str(listener.getsockname()[1])]
            if report['uncertain']:
                recovery = stack.enter_context(reserve())
                recovery.listen(1)
                recovery.settimeout(10)
                cmd += ['-qmp','tcp:127.0.0.1:'+str(recovery.getsockname()[1])]
        if i == 1 and report['faults']:
            other = stack.enter_context(reserve())
            other.listen(1)
            other.settimeout(15)
            cmd += ['-qmp','tcp:127.0.0.1:'+str(other.getsockname()[1])]
        report['commands'].append(cmd)
        g = Guest(cmd,root/f'guest{i}.log',stack)
        guests[i] = g
        if i == 1 and report['faults']:
            report['unprepared'] = {}
            bare = Monitor(other, stack, report['unprepared'])
            other.close()
            require(bare.call('query-name')['name']==name,'unexpected peer')
        if i == 0:
            q = Monitor(listener, stack, report)
            listener.close()
            require(q.call('query-name')['name'] == name, 'QEMU name mismatch')
            if report['uncertain']:
                backup = stack.enter_context(recovery.accept()[0])
                recovery.close()
                original_name = name
        if not direct:
            manager.authorize(switches[i//2],i%2,process_identity(g))
    vm = guests[0]
    owner = report['owner'] = process_identity(vm)
    report['boot'] = []
    for g, addr in zip(guests, ['1.50','1.70','2.70']):
        g.wait(lambda s:s=='QEMUM_READY',80)
        report['boot'].append(g.run('/probe base 10.51.'+addr))
    if direct:
        peer = stack.enter_context(socket.create_connection(('127.0.0.1',ports[2]),5))
    watcher = ProcessWatcher(os.getpid())
    try:
        relay = report['relay'] = dict(pid=os.getpid(),created=watcher.creation_time)
    finally:
        watcher.close()
    report['baseline'] = vm.run('/probe start')
    schema = q.call('query-qmp-schema')
    names = {x['name'] for x in schema}
    require({'netdev_add','netdev_del','device_add','device_del','DEVICE_DELETED','query-pci'} <= names,
            'required QMP features missing')
    topology = q.call('query-pci')
    require(not free_slot(topology,q.devices(),'unprepared'), 'unprepared port allowed')
    require({'primary','rp1'} <= q.devices(), 'missing primary or port')
    report['states'] = []

    def state(label):
        require(vm.child.poll() is None and process_identity(vm)==owner, 'guest process changed')
        lines = vm.run('/probe state')
        primary = [s for s in lines if s.startswith('NIC /sys/class/net/eth0 ') or s.startswith('10.51.1.0/')]
        packets = [s for s in lines if 'bytes from 10.51.1.70' in s]
        old = report['states']
        item = dict(label=label,time=time.time(),lines=lines,primary=primary,packets=len(packets),
                    ports=[manager.status(r)['ports'] for r in switches],network=q.network())
        old.append(item)
        require(len(primary)==2 and primary==old[0]['primary'], 'primary changed')
        if len(old)>1:
            require(len(packets)>old[-2]['packets'], 'primary traffic stalled')
        print(label,len(packets),flush=True)
        return item

    time.sleep(2)
    state('before')
    if report['faults']:
        report['stage'] = 'faults'
        faults(q,bare,manager,switches,relay,ports,report,stack)
        guests[1].run('ping -c 2 -W 2 10.51.1.50')
        vm.run('/probe gone '+MAC)
        state('after-faults')
        report['stage'] = 'cleanup'
        return
    report['stage'] = 'hotplug'
    for cycle in range(1 if report['uncertain'] else 2):
        dev, net = 'extra'+str(cycle), 'lanB'+str(cycle)
        op = uuid.uuid4().hex
        b = None if direct else switches[1]
        require(dev not in q.devices() and net not in q.network(), 'duplicate id')
        require(not any(MAC in s for s in report['states'][-1]['lines']), 'MAC busy')
        require(free_slot(q.call('query-pci'),q.devices(),'rp1'), 'slot unavailable')
        require(process_identity(vm)==owner, 'owner changed')
        plan = dict(device=dev,network=net,mac=MAC,bus='rp1',operation=op)
        report.setdefault('plans',[]).append(plan)
        if not direct:
            require(not manager.status(b)['ports'][1]['connected'], 'port busy')
            manager.claim(b,1,relay,op)
            plan['admission'] = 'pending'
            try:
                peer = stack.enter_context(socket.create_connection(('127.0.0.1',ports[3]),5))
                try:
                    verify_admission(peer, op)
                except Exception:
                    peer.close()
                    raise
            except Exception:
                plan['admission'] = 'failed'
                manager.claim(b,1,relay,op,release=True)
                raise
            plan['admission'] = 'verified'
        link = stack.enter_context(reserve())
        link.listen(1)
        link.settimeout(5)
        q.call('netdev_add',type='stream',id=net,server=False,
               addr=dict(type='inet',host='127.0.0.1',port=str(link.getsockname()[1])))
        client = stack.enter_context(link.accept()[0])
        link.close()
        client.settimeout(5)
        stop = threading.Event()
        thread = threading.Thread(target=forward,args=(peer,client,stop),daemon=True)
        thread.start()
        q.call('device_add',driver='virtio-net-pci',id=dev,netdev=net,mac=MAC,bus='rp1',addr='0x0')
        require(dev in q.devices() and net in q.network(), 'missing QEMU adapter')
        require(not free_slot(q.call('query-pci'),q.devices(),'rp1'),'occupied slot allowed')
        report.setdefault('exchange',[]).append(vm.run('/probe add '+MAC))
        guests[2].run('ping -c 1 -W 2 10.51.2.50')
        added = state('added'+str(cycle))
        require(direct or added['ports'][1][1]['connected'], 'B offline')
        require(q.call('qom-get',path='/machine/peripheral/'+dev,property='mac').lower()==MAC,'wrong NIC')
        if report['uncertain']:
            # Pause only this fixture so the guest cannot complete unplug yet.
            q.call('stop')
            require(not q.call('query-status')['running'], 'fixture still running')
            start = len(q.events)
            q.call('device_del',id=dev)
            def observe(monitor, offset):
                result = removal_state(monitor,dev,net,offset,process_identity(vm)==owner)
                report.setdefault('observations',[]).append(result)
                return result
            time.sleep(.25)
            require(observe(q,start)=='pending','expected delayed unplug')
            require(thread.is_alive() and net+':' in q.network(),'premature cleanup')
            q.call('cont')
            q.deleted(dev,start)
            require(observe(q,start)=='deleted','late event not reconciled')
            q.stream.close()
            q.sock.close()
            # This monitor negotiates only after deletion, so the event is unavailable.
            report['recovery'] = {}
            q = Monitor(None,stack,report['recovery'],accepted=backup)
            require(q.call('query-name')['name']==original_name,'recovery mismatch')
            require(observe(q,0)=='absent','missed event reconciliation failed')
            print('delayed unplug and fresh monitor PASS',flush=True)
        else:
            start = len(q.events)
            q.call('device_del',id=dev)
            q.deleted(dev,start)
        require(dev not in q.devices(), 'device still present')
        vm.run('/probe gone '+MAC)
        q.call('netdev_del',id=net)
        require(net not in q.network(), 'backend still listed')
        stop.set()
        thread.join(6)
        require(not thread.is_alive(),'forwarder still active')
        client.close()
        if not direct:
            peer.close()
            manager.claim(b,1,relay,op,release=True)
        time.sleep(1)
        removed = state('removed'+str(cycle))
        require(net not in removed['network'],'B leaked')
        if not direct:
            port = removed['ports'][1][1]
            require(not port['connected'] and not port.get('claim'),'port leaked')
        guests[1].run('ping -c 1 -W 2 10.51.1.50')
    report['stage'] = 'cleanup'


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--live', action='store_true', required=True)
    parser.add_argument('--faults',action='store_true',help='only rejection and rollback cases')
    parser.add_argument('--uncertain',action='store_true',help='delayed unplug and missed event')
    parser.add_argument('--direct',action='store_true',help='loopback peers only, no switch acceptance')
    args = parser.parse_args()
    root = Path('C:/workspace/qemum-5a')/uuid.uuid4().hex
    root.mkdir(parents=True)
    if args.uncertain and args.faults:
        parser.error('choose one scenario')
    report = dict(passed=False, stage='setup', direct=args.direct, faults=args.faults, uncertain=args.uncertain)
    try:
        with tempfile.TemporaryDirectory(dir=root) as tmp, ExitStack() as stack:
            run(root,Path(tmp),report,stack)
        report.update(passed=True,stage='done')
        print('PASS')
    except Exception as error:
        report['error'] = repr(error)
        raise
    finally:
        out = root/'results.json'
        out.write_text(json.dumps(report,indent=2),encoding='utf8')
        print(out)

"""Exercise DHCP over the real Windows switch's loopback Ethernet streams."""
from contextlib import ExitStack
from ipaddress import IPv4Address
import json
from pathlib import Path
import socket
import struct
import subprocess
import sys
import tempfile
import time

from build import HIDDEN, ROOT, compile_switch, compiler
from test_local_switch import quiet, receive, send

sys.path.insert(0, str(ROOT / 'src/backend'))
from vm_runtime import ProcessWatcher
from vm_stand_ipv4 import switch_dhcp_config
from vm_switch import Manager, alive


RESERVED = '10.38.1.50'
SERVER = '10.38.1.1'
CLIENT = bytes.fromhex('525400000001')
DYNAMIC_CLIENT = bytes.fromhex('525400000002')
NETWORK = '1' * 32


def ip(value):
    return IPv4Address(value).packed


def checksum(data):
    data += b'\0' * (len(data) % 2)
    total = sum(struct.unpack(f'!{len(data) // 2}H', data))
    while total >> 16:
        total = (total & 65535) + (total >> 16)
    return (~total) & 65535


def request(kind, mac=CLIENT, *, address=None, server=None, current='0.0.0.0', tagged=False):
    bootp = bytearray(240)
    bootp[:8] = b'\x01\x01\x06\x00\x12\x34\x56\x78'
    bootp[10] = 128
    bootp[12:16] = ip(current)
    bootp[28:34] = mac
    bootp[236:240] = bytes.fromhex('63825363')
    bootp += bytes((53, 1, kind))
    if address:
        bootp += b'\x32\x04' + ip(address)
    if server:
        bootp += b'\x36\x04' + ip(server)
    bootp += b'\xff'
    destination = ip(SERVER if current != '0.0.0.0' else '255.255.255.255')
    packet = bytearray(struct.pack('!BBHHHBBH4s4s', 0x45, 0, len(bootp)+28, 0, 0,
                                  64, 17, 0, ip(current), destination))
    struct.pack_into('!H', packet, 10, checksum(bytes(packet)))
    ethernet = b'\xff' * 6 + mac
    if tagged:
        ethernet += bytes.fromhex('8100000a')
    return ethernet + b'\x08\x00' + packet + struct.pack('!HHHH',68,67,len(bootp)+8,0) + bootp


def response(client, kind, expected, tagged=False):
    packet = receive(client)
    if tagged:
        assert packet[12:16] == bytes.fromhex('8100000a')
        packet = packet[:12] + packet[16:]
    assert packet[12:14] == b'\x08\x00'
    assert checksum(packet[14:34]) == 0
    assert checksum(packet[26:34] + b'\x00\x11' + packet[38:40] + packet[34:]) == 0
    assert packet[42] == 2 and packet[58:62] == ip(expected)
    options = packet[282:]
    assert options[:3] == bytes((53, 1, kind))
    while options and options[0] != 255:
        assert options[0] != 3, 'isolated network advertised a gateway'
        options = options[options[1]+2:]
    return packet


def exercise_worker(ports, renew):
    sys.stdin.buffer.read(1)
    with ExitStack() as stack:
        access, isolated, trunk = [stack.enter_context(
            socket.create_connection(('127.0.0.1', port), timeout=3)) for port in ports]
        # All three TCP connections are accepted before application frames are written.
        time.sleep(.2)
        if renew:
            arp = (b'\xff'*6+CLIENT + bytes.fromhex('08060001080006040001') +
                   CLIENT + ip(RESERVED) + b'\x00'*6 + ip(SERVER))
            send(access, arp)
            reply=receive(access)
            assert reply[20:22]==b'\x00\x02' and reply[28:32]==ip(SERVER)
            assert receive(trunk)[12:16]==bytes.fromhex('8100000a')
            send(access, request(3, current=RESERVED))
            response(access, 5, RESERVED)
            quiet(isolated)
            return
        send(access, request(1))
        offer=response(access, 2, RESERVED)
        assert receive(trunk)[12:16]==bytes.fromhex('8100000a')
        quiet(isolated)
        send(access, request(3, address=RESERVED, server=SERVER))
        response(access, 5, RESERVED)
        receive(trunk)
        # Trunk uses the same scope, but a different client's MAC cannot obtain the reservation.
        send(trunk, request(1, DYNAMIC_CLIENT, address=RESERVED, tagged=True))
        response(trunk, 2, '10.38.1.10', tagged=True)
        receive(access)
        quiet(isolated)
        # A separate server's reply on this VLAN should reach diagnostics.
        send(trunk, offer[:6] + DYNAMIC_CLIENT + bytes.fromhex('8100000a') + offer[12:])
        receive(access)
        sys.stdout.write('frames-ok\n')
        sys.stdout.flush()
        sys.stdin.buffer.read(1)


def exercise(manager, dhcp, *, renew):
    with ExitStack() as stack:
        sockets=[stack.enter_context(socket.socket()) for _ in range(3)]
        for sock in sockets:
            sock.bind(('127.0.0.1',0))
        ports=[sock.getsockname()[1] for sock in sockets]
    record=manager.start(NETWORK,ports,vlan_ports='a10;a20;t10,20',vlan_segments=[10,20],dhcp=dhcp)
    with subprocess.Popen([sys.executable,__file__,'worker',','.join(map(str,ports)),str(int(renew))],
                          stdin=subprocess.PIPE,stdout=subprocess.PIPE,creationflags=HIDDEN) as client:
        try:
            watcher=ProcessWatcher(client.pid)
            try:
                owner=dict(pid=client.pid,created=watcher.creation_time)
                for index in range(len(ports)):
                    manager.authorize(record,index,owner)
            finally:
                watcher.close()
            client.stdin.write(b'1')
            client.stdin.flush()
            if not renew:
                assert client.stdout.readline().strip()==b'frames-ok'
                state=manager.status(record)
                assert state['dhcp_vlans']==[10]
                assert any(event['category']=='dhcp-server-conflict' for event in state['events'])
            client.communicate(timeout=10)
            assert client.returncode==0
        finally:
            if client.poll() is None:
                client.kill()
                client.wait(timeout=5)
            if alive(record):
                try:
                    manager.stop(record)
                except ValueError:
                    until=time.monotonic()+5
                    while alive(record) and time.monotonic()<until:
                        time.sleep(.05)
                    assert not alive(record), 'helper did not exit after final owner'


def compile_fixture(output):
    executable=output/'DhcpTestHost.exe'
    subprocess.run([compiler(),'/nologo','/target:exe','/main:DhcpTestHost',
                    '/reference:System.Web.Extensions.dll','/out:'+str(executable),
                    *map(str,sorted((ROOT/'src/switch').glob('*.cs'))),
                    str(ROOT/'tests/switch/DhcpTestHost.cs')],check=True)
    return executable


def exercise_fixture(root, dhcp, output):
    executable=compile_fixture(output)
    active=root/'stand-runtime/active'
    active.mkdir(parents=True)
    marker=active/'fixture.lock'
    marker.with_suffix('.lock.dhcp.json').write_text(json.dumps(dhcp),encoding='utf-8')
    for renew in (False,True):
        with subprocess.Popen([str(executable),str(marker)],stdin=subprocess.PIPE,stdout=subprocess.PIPE,
                              text=True,creationflags=HIDDEN) as helper:
            try:
                status=json.loads(helper.stdout.readline())
                ports=','.join(str(row['port']) for row in status['ports'])
                subprocess.run([sys.executable,__file__,'worker',ports,str(int(renew))],
                               input=b'11',check=True,timeout=12,creationflags=HIDDEN)
                helper.stdin.write('status\n')
                helper.stdin.flush()
                state=json.loads(helper.stdout.readline())
                assert state['dhcp_vlans']==[10]
                assert state['dhcp_leases']==[dict(vlan=10,leased=1,offered=0 if renew else 1,declined=0)]
                if not renew:
                    assert any(event['category']=='dhcp-server-conflict' for event in state['events'])
                helper.communicate('quit\n',timeout=5)
                assert helper.returncode == 0
            finally:
                if helper.poll() is None:
                    helper.kill()
                    helper.wait(timeout=5)


def main(fixture):
    scope=dict(mode='dhcp-reserved',subnet='10.38.1.0/24',server=SERVER,
               pool_start='10.38.1.10',pool_end='10.38.1.20',
               reservations=[dict(mac='52:54:00:00:00:01',ip=RESERVED)])
    dhcp=switch_dhcp_config('2'*32,dict(id=NETWORK, segments=[
        dict(vlan=10,ipv4=scope),dict(vlan=20,ipv4=dict(mode='manual'))]))
    output=ROOT/'build/switch-dhcpv4'
    output.mkdir(parents=True,exist_ok=True)
    if not fixture:
        compile_switch(output)
    with tempfile.TemporaryDirectory(dir=ROOT/'build',prefix='dhcp-switch-') as name:
        if fixture:
            exercise_fixture(Path(name),dhcp,output)
        else:
            manager=Manager(name,output/'QemuM.Switch.exe')
            exercise(manager,dhcp,renew=False)
            exercise(manager,dhcp,renew=True)
    print('PASS reserved and dynamic DHCP, VLAN isolation, conflict event, ARP and renewal after restart')


if __name__=='__main__':
    if sys.argv[1:2]==['worker']:
        exercise_worker(list(map(int,sys.argv[2].split(','))),sys.argv[3]=='1')
    else:
        main('--fixture' in sys.argv)

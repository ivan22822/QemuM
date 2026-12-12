"""One disposable Alpine guest. Real 5B unplug and QMP, simulated switch and relay."""
import argparse
from contextlib import ExitStack
import gzip
from hashlib import sha256
from pathlib import Path
import shutil
import tempfile
from unittest.mock import Mock, patch
import uuid

from test_switch_live import INIT, Guest, cpio_file, iso_boot, reserve
from test_stand_hot_live import SHA
from test_switch_dhcp_live import process_identity
from vm_nic_remove import Removal
from vm_nic_hotplug import epoch
import vm


def run(root,stack):
    image=(Path.home()/'Downloads/alpine-virt-3.24.3-x86_64.iso').read_bytes()
    if sha256(image).hexdigest()!=SHA:
        raise ValueError('Alpine checksum')
    boot=iso_boot(image)
    overlay=cpio_file('init',INIT)+cpio_file('TRAILER!!!',b'',0)
    (root/'initrd').write_bytes(boot['initramfs-virt']+gzip.compress(overlay,mtime=0))
    (root/'kernel').write_bytes(boot['vmlinuz-virt'])
    (root/'modules').write_bytes(boot['modloop-virt'])
    name='unplug'+uuid.uuid4().hex[:8]
    listener=stack.enter_context(reserve())
    listener.listen(1)
    listener.settimeout(6)
    port=listener.getsockname()[1]
    with reserve() as lease:
        qmp=lease.getsockname()[1]
    cmd=[shutil.which('qemu-system-x86_64'),'-name',name,'-machine','q35,accel=tcg',
         '-nodefaults','-display','none','-m','192','-serial','stdio','-no-reboot',
         '-qmp',f'tcp:127.0.0.1:{qmp},server=on,wait=off','-kernel',str(root/'kernel'),
         '-initrd',str(root/'initrd'),'-append','console=ttyS0 panic=1',
         '-drive','if=virtio,format=raw,readonly=on,file='+str(root/'modules'),
         '-netdev','hubport,id=lan,hubid=0','-device','virtio-net-pci,id=primary,netdev=lan',
         '-device','pcie-root-port,id=rp1,chassis=1,slot=1']
    guest=Guest(cmd,root/'serial.log',stack)
    guest.wait(lambda line:line=='QEMUM_READY',80)
    owner=process_identity(guest)
    mac='52:54:00:11:33:44'
    def query(command,args=None):
        return vm.qmp_command(name,qmp,command,args,timeout=4)
    query('netdev_add',dict(type='stream',id='branch',server=False,
          addr=dict(type='inet',host='127.0.0.1',port=str(port))))
    stack.enter_context(listener.accept()[0])
    query('device_add',dict(id='extra',driver='virtio-net-pci',mac=mac,bus='rp1',addr='0x0',netdev='branch'))
    guest.run('for i in 1 2 3 4 5; do grep -q '+mac+' /sys/class/net/*/address && break; sleep 1; done; grep -q '+mac+' /sys/class/net/*/address')
    key='1'*32
    plan=dict(stand_id='2'*32,vm_id=name,vm_epoch=epoch(owner),run_id='3'*32,network_id=key,
              port_id=2,device_id='extra',netdev_id='branch',mac=mac,model='virtio-net-pci',
              slot='rp1',mode='temporary',action='remove',plan_revision=1)
    op=Removal(Mock(),dict(plan=plan,confirm=mac,operation_id='4'*32))
    op.name=name
    op.config=dict(qmp_port=qmp)
    op.owner=owner
    op.host=Mock()
    op.host.identity.side_effect=lambda *_:process_identity(guest)
    op.host.service.query.side_effect=lambda n,c,cmd,args,timeout:query(cmd,args)
    op.op='5'*32
    op.switch=dict(pid=777,created=111,ports=[15000,15001,15002])
    op.index=2
    op.relay=dict(port=port)
    op.manager=Mock()
    op.control=Mock()
    status=dict(connected=True,authorized=True,claim=op.op,port=15002)
    op.manager.status.return_value=dict(ports=[{},{},status])
    op.manager.claim.side_effect=lambda *a,**kw:status.update(connected=False,authorized=False,claim=None)
    op.control.status.return_value=dict(operation=op.op,connected=True,guest_connected=True,
        target=dict(kind='switch',network=key,port=15002,pid=777,created=111))
    steps=[]
    with patch.object(vm,'ROOT',root/'machines'):
        (root/'machines').mkdir()
        op.drive(steps.append)
    if steps!=['removal_pending','device_absent','detached']:
        raise RuntimeError(steps)
    guest.run('test -e /sys/class/net/eth0 && ! grep -q '+mac+' /sys/class/net/*/address')
    print('Alpine unplug, primary retained and backend removed PASS')


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--live',required=True,action='store_true')
    parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp, ExitStack() as stack:
        run(Path(tmp),stack)

"""Simulated VDI headers and tool replies, never opens a real VirtualBox VM."""
from contextlib import nullcontext
import json
from pathlib import Path
import struct
import sys
import tempfile
import time
import unittest
from unittest.mock import patch
import uuid

sys.path.insert(0,str(Path(__file__).resolve().parents[2]/'src/backend'))
import vm
import vm_vbox as vbox
import vm_vbox_move as move
from vm_backend import Service
from vm_snapshots import configured_disks


def vdi(path, parent=None):
    raw = bytearray(512)
    ident, changed = uuid.uuid4(), uuid.uuid4()
    struct.pack_into('<IIII',raw,64,0xbeda107f,0x10001,400,4 if parent else 1)
    struct.pack_into('<Q',raw,368,4096)
    raw[392:424] = ident.bytes_le+changed.bytes_le
    if parent:
        raw[424:456] = parent[0].bytes_le+parent[1].bytes_le
    path.write_bytes(raw)
    return ident,changed


class VBoxTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.addCleanup(setattr,vm,'ROOT',vm.ROOT)
        self.service = Service(self.root)
        self.addCleanup(self.service.pool.shutdown)
        vm.ROOT.mkdir()
        self.source = self.root/'machine.vbox'
        self.target = self.root/'result'
        self.args = dict(action='preview',name='copy',path=str(self.source),target=str(self.target),offline=True,network='off')
        self.base = vdi(self.root/'base.vdi')
        self.active = vdi(self.root/'child.vdi',self.base)
        self.second = vdi(self.root/'data.vdi')
        self.xml = f'''<VirtualBox xmlns="http://www.virtualbox.org/"><Machine uuid="{uuid.uuid4()}" OSType="Debian_64">
        <MediaRegistry><HardDisks><HardDisk uuid="{self.base[0]}" format="VDI" location="base.vdi">
        <HardDisk uuid="{self.active[0]}" format="VDI" location="child.vdi"/></HardDisk>
        <HardDisk uuid="{self.second[0]}" format="VDI" location="data.vdi"/></HardDisks></MediaRegistry>
        <Snapshot><StorageControllers><StorageController type="AHCI"><AttachedDevice type="HardDisk">
        <Image uuid="{self.base[0]}"/></AttachedDevice></StorageController></StorageControllers></Snapshot>
        <Hardware><CPU count="4"/><Memory RAMSize="2048"/><Firmware type="BIOS"/>
        <Network><Adapter enabled="true" MACAddress="080027012345"><BridgedInterface/></Adapter></Network>
        <StorageControllers><StorageController name="SATA" type="AHCI">
        <AttachedDevice type="HardDisk" port="1" device="0"><Image uuid="{self.second[0]}"/></AttachedDevice>
        <AttachedDevice type="HardDisk" port="0" device="0"><Image uuid="{self.active[0]}"/></AttachedDevice>
        </StorageController></StorageControllers></Hardware></Machine></VirtualBox>'''
        self.source.write_text(self.xml)
        self.calls = []
        for key,value in [('vm_lock',lambda *a:nullcontext()),('image_tool',lambda fn:'qemu-img'),
                          ('state',lambda *a:True),('vbox_exe',lambda:'VBoxManage'),('run',self.tool)]:
            p = patch.object(move,key,value)
            p.start()
            self.addCleanup(p.stop)

    def tool(self,command,cancelled):
        self.calls.append(command)
        if command[1] == 'clonemedium':
            self.assertEqual(command[3],str(self.active[0]))
            Path(command[4]).write_bytes(b'A'*4096)
        elif command[1] == 'convert':
            Path(command[-1]).write_bytes(Path(command[-2]).read_bytes())
        elif command[1] == 'compare':
            self.assertEqual(Path(command[-2]).read_bytes(),Path(command[-1]).read_bytes())
        elif command[1] == 'info':
            return '{"virtual-size":4096,"format":"qcow2"}'
        elif command[1] != 'check':
            raise AssertionError(command)

    def test_disabled_machine_owns_destination(self):
        (vm.ROOT/'old.json.disabled').write_text(json.dumps(dict(disk_path=str(self.target/'disk-0.qcow2'))))
        with self.assertRaisesRegex(ValueError,'old'):
            move.preview('copy',self.args)
        self.empty()

    def plan(self):
        plan,view = move.preview('copy',self.args)
        self.assertFalse(view['conflicts'])
        return plan

    def execute(self,plan,cancelled=lambda:False):
        return move.execute(plan,lambda *a:None,cancelled,lambda:None)

    def empty(self):
        self.assertFalse(self.target.exists())
        self.assertFalse(vm.config_path('copy').exists())
        self.assertFalse(list(self.root.glob('.qemum-*')))

    def test_namespace_active_child_and_order(self):
        info = vbox.parse(self.source)
        self.assertEqual(info['cores'],4)
        self.assertEqual(info['networks'],['BridgedInterface'])
        self.assertEqual([d['port'] for d in info['disks']],[0,1])
        self.assertEqual([l['id'] for l in info['disks'][0]['chain']],[str(self.active[0]),str(self.base[0])])
        self.empty()

    def test_incomplete_chain_and_standalone_child(self):
        (self.root/'base.vdi').unlink()
        for path in [self.source,self.root/'child.vdi']:
            with self.assertRaises(ValueError):
                vbox.parse(path)
        self.empty()

    def test_parent_never_replaces_active_child(self):
        self.source.write_text(self.xml.replace('<Image uuid="'+str(self.active[0]),'<Image uuid="'+str(self.base[0])))
        with self.assertRaisesRegex(ValueError,'родительский'):
            self.plan()

    def test_wrong_parent(self):
        raw = bytearray((self.root/'base.vdi').read_bytes())
        raw[408] ^= 1
        (self.root/'base.vdi').write_bytes(raw)
        with self.assertRaisesRegex(ValueError,'родителя'):
            self.plan()

    def test_unsupported_controller_or_state(self):
        for xml in [self.xml.replace('AHCI','NVMe'),self.xml.replace('<Machine ','<Machine stateFile="old.sav" '),
                    self.xml.replace('<Machine ','<Machine state="Running" '),'<!DOCTYPE xml>'+self.xml]:
            self.source.write_text(xml)
            with self.assertRaises(ValueError):
                self.plan()
        self.empty()

    def test_unavailable_vboxmanage(self):
        with self.assertRaisesRegex(ValueError,'полную копию'):
            vbox.state(vbox.parse(self.source),self.source,None)

    def test_state_checks_active_id_and_path(self):
        info = vbox.parse(self.source)
        lines = ['VMState="poweroff"',f'CfgFile="{self.source}"']
        for d in info['disks']:
            layer = d['chain'][0]
            lines.extend(['"SATA-{}-0"="{}"'.format(d['port'],layer['path']),
                          '"SATA-ImageUUID-{}-0"="{}"'.format(d['port'],layer['id'])])
        with patch.object(vbox.subprocess,'run') as command:
            command.return_value.returncode = 0
            good = '\n'.join(lines)
            command.return_value.stdout = good.encode()
            self.assertTrue(vbox.state(info,self.source,'mock'))
            for bad in (good.replace('poweroff','paused'),good.replace(str(self.active[0]),str(self.base[0]))):
                command.return_value.stdout = bad.encode()
                with self.assertRaises(ValueError):
                    vbox.state(info,self.source,'mock')

    def test_network_offline_confirmation_and_windows_gate(self):
        self.source.write_text(self.xml.replace('Debian_64','Windows10_64'))
        args = dict(self.args,network='',offline=False)
        _, view = move.preview('copy',args)
        self.assertFalse(view['operation_id'])
        self.assertEqual(len(view['conflicts']),3)
        self.empty()

    def test_efi_requires_firmware(self):
        self.source.write_text(self.xml.replace('BIOS','EFI'))
        self.assertFalse(move.preview('copy',self.args)[1]['operation_id'])
        bios = self.root/'OVMF.fd'
        bios.write_bytes(bytes(1024**2))
        self.args['bios'] = str(bios)
        self.assertIn(str(bios),move.config(self.plan())['extra_args'])

    def test_two_disk_job(self):
        prior = {p:p.read_bytes() for p in self.root.glob('*.v*')}
        rpc = self.service.vbox_transfer
        with self.assertRaises(ValueError):
            rpc(dict(self.args,action='preview'))
        key = self.service.vbox_transfer_preview(self.args)['operation_id']
        with self.assertRaises(ValueError):
            self.service.vbox_transfer_status(dict(action='start',name='copy',operation_id=key))
        self.assertIsNone(self.service.transfers.row)
        rpc(dict(action='start',name='copy',operation_id=key))
        for _ in range(500):
            row = self.service.vbox_transfer_status(dict(action='status',name='copy',operation_id=key))
            if row['done']:
                break
            time.sleep(.01)
        self.assertTrue(row['done'])
        self.assertNotIn('error',row)
        data = vm.load('copy')
        self.assertEqual(data['network_adapters'],[])
        args = vm.build_args('copy',data)
        self.assertIn('q35',args)
        self.assertIn('ide-hd,drive=vboxdisk1,bus=ide.1,unit=0',args)
        self.assertEqual([d.read_bytes() for d in configured_disks(data)],[b'A'*4096,prior[self.root/'data.vdi']])
        self.assertEqual(prior,{p:p.read_bytes() for p in prior})
        self.assertEqual(sum(cmd[1]=='compare' for cmd in self.calls),2)

    def test_single_ide_nat(self):
        self.args.update(path=str(self.root/'data.vdi'),driver=True,qga=True,standalone='bios-ide',network='nat')
        self.execute(self.plan())
        data = vm.load('copy')
        self.assertNotEqual(data['guest_agent_port'],data['qmp_port'])
        self.assertIn('pc',vm.build_args('copy',data))
        self.assertEqual(data['network_adapters'][0]['type'],'user')

    def test_cancel_retry(self):
        self.execute_cancel()
        self.execute(self.plan())
        self.assertTrue(vm.config_path('copy').exists())

    def execute_cancel(self):
        with self.assertRaises(InterruptedError):
            self.execute(self.plan(),lambda:bool(self.calls))
        self.empty()

    def test_failure_after_first_disk(self):
        original = move.publish
        def fail(src,dest):
            if dest.name == 'disk-1.qcow2':
                raise OSError('stop')
            original(src,dest)
        with patch.object(move,'publish',fail),self.assertRaises(OSError):
            self.execute(self.plan())
        self.empty()

    def test_changed_after_preview(self):
        plan = self.plan()
        self.source.write_text(self.xml+' ')
        with self.assertRaises(ValueError):
            self.execute(plan)
        self.empty()

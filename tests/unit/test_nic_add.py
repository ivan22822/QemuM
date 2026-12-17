"""5B QMP test. Two local sockets stand in for the relay and switch; no guest disks."""
from contextlib import ExitStack
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import time
import unittest
from unittest.mock import Mock, patch
import uuid

sys.path.insert(0,str(Path(__file__).resolve().parents[2]/'src/backend'))
import vm
from vm_nic_add import Addition, preparation, selection, view
from vm_nic_hotplug import NicConflict
from vm_stand_runtime import reserve


class PlanTests(unittest.TestCase):
    def test_allowed_profile_only(self):
        choice=dict(vm='a',network_id='2'*32)
        group=dict(id='2'*32,name='B',members=[dict(vm='b'),dict(vm='c')])
        row=dict(switches=[group])
        cfg=dict(launch_profile='tcg',network_adapters=[dict(model='virtio-net-pci',mac='52:54:00:11:22:33')])
        self.assertEqual(preparation(choice,row,{'a':cfg})['port_id'],2)
        self.assertEqual(preparation(choice,row,{'a':dict(cfg,launch_profile='whpx')})['port_id'],2)
        for override in (dict(launch_profile='invalid'),dict(disk_bus='ide'),dict(extra_args=['-device','pcie-root-port,id=rp1'])):
            with self.assertRaises(NicConflict):
                preparation(choice,row,{'a':dict(cfg,**override)})
        with self.assertRaises(NicConflict):
            preparation(choice,dict(switches=[dict(group,segments=[])]),{'a':cfg})


@unittest.skipUnless(shutil.which('qemu-system-x86_64'),'QEMU needed')
class QmpTests(unittest.TestCase):
    def setUp(self):
        stack=ExitStack()
        self.addCleanup(stack.close)
        self.name='nic'+uuid.uuid4().hex[:8]
        with reserve() as s:
            port=s.getsockname()[1]
        proc=subprocess.Popen([shutil.which('qemu-system-x86_64'),'-name',self.name,
            '-machine','q35,accel=tcg','-nodefaults','-display','none','-m','128',
            '-qmp',f'tcp:127.0.0.1:{port},server=on,wait=off',
            '-device','pcie-root-port,id=rp1,chassis=1,slot=1',
            '-netdev','hubport,id=lan,hubid=0','-device','virtio-net-pci,id=primary,netdev=lan'],
            creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
        self.proc=proc
        self.qmp_port=port
        stack.callback(proc.wait,5)
        stack.callback(proc.kill)
        self.calls=[]
        self.inject=None
        def query(name,config,command,args=None,timeout=3):
            self.calls.append(command)
            if command=='device_add' and self.inject=='reject':
                args=dict(args,bus='absent')
            result=vm.qmp_command(name,port,command,args,timeout)
            if command=='device_add' and self.inject=='lost':
                raise TimeoutError('reply lost')
            return result
        deadline=time.monotonic()+8
        while True:
            try:
                if query(self.name,{},'query-status')['running']:
                    break
            except OSError:
                pass
            if time.monotonic()>deadline:
                self.fail('QMP not available')
            time.sleep(.1)
        time.sleep(1)
        runtime=Mock()
        runtime.host.service.query.side_effect=query
        identity=dict(pid=proc.pid,created=111)
        runtime.host.identity.return_value=identity
        runtime.host.config.return_value={}
        key='2'*32
        row=dict(id='1'*32,revision=1,members=[self.name])
        slot=dict(vm=self.name,network_id=key,port_id=2)
        journal=dict(nic_slot=slot,owned={self.name:dict(identity=identity)},
                     switches={key:dict(run_id='3'*32,ports=[15000,15001,15002],pid=100,created=123)})
        self.op=uuid.uuid4().hex
        self.add=Addition(runtime,dict(plan=selection(row,journal),operation_id=self.op))
        self.manager=runtime.host.switch_manager.return_value
        public=dict(port=15002,claim=None,connected=False,authorized=False)
        self.manager.status.return_value=dict(ports=[{},{},public])
        def claim(record,index,relay,op,release=False):
            public.update(claim=None if release else op,authorized=not release,connected=not release)
        self.manager.claim.side_effect=claim
        self.control=Mock()
        def launch(port,save,temporary_nic):
            listener=stack.enter_context(socket.socket())
            listener.bind(('127.0.0.1',port))
            listener.listen(1)
            listener.settimeout(4)
            self.listener=listener
            record=dict(port=port,pid=200,created=321)
            save(record)
            return record
        def status(record):
            if not hasattr(self,'client'):
                self.client=stack.enter_context(self.listener.accept()[0])
            return dict(guest_connected=True)
        self.control.launch.side_effect=launch
        self.control.status.side_effect=status
        with patch('vm_nic_add.RelayControl',return_value=self.control):
            self.add.prepare(row,journal)
        self.steps=[]

    def step(self,state,*args,**kwargs):
        self.steps.append(state)

    @unittest.skipUnless(sys.platform=='win32','Windows file sharing required')
    def test_locked_journal_after_device_add(self):
        from tempfile import TemporaryDirectory
        from vm_stand_runtime import Runtime
        from vm_nic_hotplug import execute, inspect_card
        req=self.add.request
        plan={k:v for k,v in req.items() if k!='operation_id'}
        with TemporaryDirectory() as folder, ExitStack() as locks:
            runtime=Runtime(folder,self.add.host)
            path=Path(folder)/'stand-runtime'/(req['stand_id']+'.json')
            def write(data):
                runtime._journal(req['stand_id'],data)
            def run(journal):
                return execute(journal,req,plan,self.add.owner,write,self.add.drive,
                               lambda old:inspect_card(req,self.add.query,self.add.port(),self.op))
            write({})
            with path.open('rb') as guard:
                before=guard.read()
                with self.assertRaises(PermissionError):
                    run({})
                self.assertEqual(path.read_bytes(),before)
                self.assertNotIn('netdev_add',self.calls)
            original=self.add.query
            saved=[]
            def query(command,args=None):
                result=original(command,args)
                if command=='device_add':
                    saved.append(locks.enter_context(path.open('rb')).read())
                return result
            with patch.object(self.add,'query',query),self.assertRaisesRegex(NicConflict,'Исход NIC неизвестен'):
                run({})
            self.assertEqual(path.read_bytes(),saved[0])
            locks.close()
            journal=runtime._journal(req['stand_id'])
            self.assertEqual(journal['nic_pending'],self.op)
            self.assertEqual(run(journal)['state'],'attached')
            self.assertNotIn('nic_pending',runtime._journal(req['stand_id']))
            self.assertEqual(self.calls.count('device_add'),1)
            self.assertNotIn('netdev_del',self.calls)

    def test_success(self):
        from vm_nic_hotplug import execute
        from vm_stand_diagnostics import summarize
        journal={}
        req=self.add.request
        plan={k:v for k,v in req.items() if k!='operation_id'}
        def run():
            return execute(journal,req,plan,self.add.owner,lambda snapshot:None,self.add.drive,None)
        first=run()
        self.assertEqual(first['state'],'attached')
        self.assertEqual(run(),first)
        group=dict(id=req['network_id'],name='B',members=[])
        ports=self.manager.status.return_value
        network=dict(status=ports,temporary_adapters=[journal['nic_attached'][self.name]['binding']])
        diagnostics=summarize(dict(switches=[group],links=[]),{self.name:{}},{self.name:'running'},
                              {group['id']:network})
        self.assertTrue(diagnostics[0]['members'][0]['temporary'])
        self.assertTrue(diagnostics[0]['members'][0]['connected'])
        self.assertEqual(self.calls.count('device_add'),1)

    @unittest.skipUnless(sys.platform=='win32','Windows process identity required')
    def test_replaced_process_after_reservation(self):
        from vm_runtime import watch_qmp_process
        def identity(*_):
            watcher=watch_qmp_process(self.qmp_port)
            try:return dict(pid=watcher.pid,created=watcher.creation_time)
            finally:watcher.close()
        self.add.owner=identity()
        self.add.host.identity.side_effect=identity
        def replace_at_reservation(state,*args,**kwargs):
            if state!='reserved':return
            self.proc.kill()
            self.proc.wait(5)
            replacement=subprocess.Popen(self.proc.args,creationflags=subprocess.CREATE_NO_WINDOW)
            self.addCleanup(replacement.wait,5)
            self.addCleanup(replacement.kill)
            deadline=time.monotonic()+15
            while time.monotonic()<deadline:
                try:
                    if vm.qmp_command(self.name,self.qmp_port,'query-status',timeout=2)['running']:break
                except OSError:pass
                time.sleep(.1)
            else:self.fail('Replacement QMP unavailable')
            self.assertNotEqual(identity()['pid'],self.add.owner['pid'])
            self.assertEqual(identity()['pid'],replacement.pid)
            # Another owner has taken the test port while the first operation waited.
            self.manager.status.return_value['ports'][2]['claim']='b'*32
        with self.assertRaisesRegex(NicConflict,'Процесс QEMU изменился'):
            self.add.drive(replace_at_reservation)
        self.assertNotIn('netdev_add',self.calls)
        self.assertNotIn('device_add',self.calls)
        self.assertNotIn('netdev_del',self.calls)
        self.assertEqual(self.manager.claim.call_count,1)
        self.assertEqual(self.manager.status.return_value['ports'][2]['claim'],'b'*32)

    def test_rejected_device_releases(self):
        self.inject='reject'
        self.add.drive(self.step)
        self.assertEqual(self.steps[-1],'rejected')
        self.assertEqual(self.calls.count('netdev_del'),1)
        self.control.stop.assert_called_once()
        self.assertTrue(self.manager.claim.call_args.kwargs['release'])

    def test_lost_reply_keeps_backend(self):
        self.inject='lost'
        with self.assertRaises(NicConflict):
            self.add.drive(self.step)
        self.assertNotIn('netdev_del',self.calls)
        self.control.stop.assert_not_called()
        self.assertEqual(self.calls.count('device_add'),1)


if __name__=='__main__':
    unittest.main()

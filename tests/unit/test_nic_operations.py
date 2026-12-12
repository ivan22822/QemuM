"""5B control boundary, disposable store, no QEMU or switch."""
from copy import deepcopy
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock, patch
from test_stand_runtime import FakeHost, Runtime, Store, create, upgrade, fingerprint

from vm_nic_hotplug import NicConflict, epoch, vm_guard


class OperationTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = temp.name
        self.host = FakeHost()
        self.host.active['a'] = dict(pid=101,created=111)
        self.reopen()
        network, run = '2'*32, '3'*32
        row = upgrade(create('Lab',['a','b']))
        row.update(schema_version=4,multicast=[],switches=[dict(id=network,name='LAN',
                   members=[dict(vm=n,nic='lan') for n in row['members']])])
        row = Store(self.root).save(row,0)
        self.key = row['id']
        switch = dict(network_id=network,run_id=run,pipe='qemum-switch-'+run,
                      ports=[15000,15001,15002],protocol=1,pid=200,created=100,
                      executable='fixture',sha256='0'*64)
        self.request = dict(operation_id='1'*32,stand_id=self.key,vm_id='a',run_id=run,vm_epoch=epoch(self.host.active['a']),
                            plan_revision=row['revision'],network_id=network,port_id=2,
                            mac='52:54:00:11:22:33',model='virtio-net-pci',slot='rp1',
                            device_id='extra',netdev_id='extraNet',action='add',mode='temporary')
        owner = dict(identity=self.host.active['a'],config_hash=self.host.config_hash('a'))
        self.rt._journal(self.key,dict(owned={'a':owner},topology=fingerprint(row),switches={network:switch}))
        self.plan = dict(self.request)
        del self.plan['operation_id']
        self.drive = Mock(side_effect=self.add)
        self.observe = Mock(return_value='unknown')
        self.port = dict(port=15002,claim='1'*32,authorized=True,connected=True)
        self.host.switch_manager=Mock()
        self.host.switch_manager.return_value.status.return_value=dict(ports=[{},{},self.port])

    def reopen(self):
        self.rt = Runtime(self.root,self.host)
        self.addCleanup(self.rt.close)

    def call(self,**changes):
        return self.rt._nic_operation(dict(self.request,**changes),
                                      prepare=lambda *_:deepcopy(self.plan),
                                      drive=self.drive,observe=self.observe)

    def journal(self):
        return self.rt._journal(self.key)

    def add(self,step):
        self.assertEqual(self.journal()['nic_pending'],self.request['operation_id'])
        for state in ('reserved','backend_ready','attached'):
            step(state)

    def test_duplicate_after_restart(self):
        result = self.call()
        self.reopen()
        self.assertEqual(self.call(),result)
        self.drive.assert_called_once()
        self.assertEqual(result['next_launch'],'unchanged')
        self.assertEqual(result['guest'],'unknown')
        with self.assertRaises(NicConflict):
            self.call(mac='52:54:00:11:22:34')

    def test_existing_port_even_with_bad_plan(self):
        self.plan['port_id']=1
        with self.assertRaisesRegex(ValueError,'подготовленный порт'):
            self.call(port_id=1)
        self.drive.assert_not_called()

    def test_reserved_relay_slot(self):
        row = self.rt.store.read(self.key)
        row['members'].extend(['c','d'])
        row['switches'].append(dict(id='f'*32,name='Second',
                                   members=[dict(vm=n,nic='lan') for n in ('c','d')]))
        journal = self.journal()
        journal.update(hot=dict(endpoint=dict(vm='c',nic='lan')),topology=fingerprint(row))
        self.rt._journal(self.key,journal)
        with patch.object(self.rt.store,'read',return_value=row):
            with self.assertRaisesRegex(ValueError,'подготовленный порт'):
                self.call()
        self.drive.assert_not_called()

    def test_crash_and_read_only_recovery(self):
        def crash(step):
            step('reserved')
            step('backend_ready')
            raise TimeoutError()
        self.drive.side_effect = crash
        with self.assertRaises(TimeoutError):
            self.call()
        self.reopen()
        self.assertEqual(self.call()['state'],'unknown')
        self.assertEqual(self.observe.call_args.args[0]['state'],'backend_ready')
        with self.assertRaises(NicConflict):
            self.call(operation_id='4'*32)
        with self.assertRaises(NicConflict):
            self.rt.hot_network(dict(id=self.key,revision=self.plan['plan_revision']))
        with self.assertRaises(NicConflict):
            self.rt.move_vlan(self.key,self.plan['plan_revision'],'2'*32,'a','lan','5'*32)
        self.observe.return_value = 'attached'
        self.assertEqual(self.call()['state'],'attached')
        self.assertNotIn('nic_pending',self.journal())
        self.drive.assert_called_once()

    def test_intent_write_failure(self):
        with patch('vm_stand_runtime.replace_file',side_effect=PermissionError()):
            with self.assertRaises(PermissionError):
                self.call()
        self.drive.assert_not_called()
        self.assertNotIn('nic_pending',self.journal())

    def test_lost_final_write(self):
        def fail(step):
            step('reserved')
            step('backend_ready')
            with patch('vm_stand_runtime.replace_file',side_effect=OSError('full')):
                step('attached')
        self.drive.side_effect = fail
        with self.assertRaises(OSError):
            self.call()
        self.reopen()
        self.observe.return_value = 'attached'
        self.assertEqual(self.call()['reason'],'reconciled')
        self.drive.assert_called_once()

    def test_reject_stale_or_invalid(self):
        for change in (dict(mode='persistent'),dict(mac='ff:ff:ff:ff:ff:ff'),
                       dict(port_id=True),dict(port_id=0),dict(plan_revision=999),
                       dict(run_id='0'*32),dict(pid=123),dict(vm_id='other')):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.call(**change)
        self.host.active['a']['created'] += 1
        with self.assertRaises(ValueError):
            self.call()
        self.drive.assert_not_called()

    def test_remove_owned_only(self):
        self.plan['action']='remove'
        with self.assertRaises(NicConflict):
            self.call(action='remove')
        self.plan['action']='add'
        self.call()
        self.plan.update(action='remove',device_id='primary')
        with self.assertRaises(NicConflict):
            self.call(action='remove',operation_id='4'*32,device_id='primary')
        self.plan['device_id']='extra'
        def detach(step):
            step('removal_pending')
            step('device_absent')
            self.port.update(connected=False,authorized=False,claim=None)
            step('detached')
        self.drive.side_effect=detach
        self.assertEqual(self.call(action='remove',operation_id='4'*32)['state'],'detached')
        self.assertFalse(self.journal()['nic_attached'])

    def test_invalid_transition_stays_fenced(self):
        self.drive.side_effect=lambda step:step('attached')
        with self.assertRaises(NicConflict):
            self.call()
        self.assertIn('nic_pending',self.journal())

    def test_foreign_claim_cannot_be_committed(self):
        self.port['claim']='c'*32
        with self.assertRaisesRegex(ValueError,'Резерв'):
            self.call()
        journal=self.journal()
        self.assertEqual(journal['nic_operations'][journal['nic_pending']]['state'],'intent')

    def interrupt(self):
        self.drive.side_effect = TimeoutError()
        with self.assertRaises(TimeoutError):
            self.call()
        self.reopen()

    def test_control_and_snapshot_fences_survive_restart(self):
        from vm_snapshot_store import operation_lock
        import vm_backend
        self.interrupt()
        machines=Path(self.root)/'machines'
        with patch.object(vm_backend.vm,'ROOT',machines):
            with self.assertRaises(NicConflict):
                vm_backend.Service.control(vm_backend.Service.__new__(vm_backend.Service),
                                           dict(name='a',action='quit',confirm='a'))
            with self.assertRaises(NicConflict), operation_lock(machines,'A'):
                self.fail('unexpected snapshot lock')
            with operation_lock(machines,'b'):
                vm_guard(machines,'b')

    def test_archive_then_reject_old_request(self):
        self.interrupt()
        self.host.active['a']['created']+=1
        self.host.switch_manager=Mock()
        self.host.switch_manager.return_value.check.return_value=False
        row=self.rt.store.read(self.key)
        journal=self.journal()
        self.rt._nic_reconcile(self.key,row,journal)
        self.assertNotIn('nic_pending',journal)
        self.assertEqual(len(list((Path(self.root)/'stand-runtime'/'nic-history'/self.key).glob('*.json'))),1)
        journal['owned']['a']['identity']=self.host.active['a']
        self.rt._journal(self.key,journal)
        with self.assertRaises(NicConflict):
            self.call()
        self.drive.assert_called_once()

    def test_live_reservation_prevents_retirement(self):
        self.interrupt()
        self.host.active.clear()
        self.host.switch_manager=Mock()
        self.host.switch_manager.return_value.status.return_value=dict(ports=[{}, {}, dict(connected=True)])
        with self.assertRaises(ValueError):
            self.rt._nic_reconcile(self.key,self.rt.store.read(self.key),self.journal())
        self.assertIn('nic_pending',self.journal())

    def test_read_only_reconciliation_after_lost_reply(self):
        self.interrupt()
        self.host.switch_manager=Mock()
        port=dict(connected=True,authorized=True,claim=self.request['operation_id'],port=15002)
        self.host.switch_manager.return_value.status.return_value=dict(ports=[{}, {},port])
        self.host.service=Mock()
        def query(name,config,command,args,timeout):
            if command=='query-pci':
                child=dict(slot=0,function=0,qdev_id='extra')
                return [dict(devices=[dict(qdev_id='rp1',pci_bridge=dict(devices=[child]))])]
            if command=='qom-list':
                return [dict(name='rp1'),dict(name='extra',type='child<virtio-net-pci>')]
            if command=='human-monitor-command':
                return 'extra: index=0,type=nic,model=virtio-net-pci\n \\ extraNet: index=0,type=stream,tcp:127.0.0.1:1234'
            if command=='qom-get':
                return {'netdev':'extraNet','mac':self.request['mac']}[args['property']]
            self.fail(command)
        self.host.service.query.side_effect=query
        row=self.rt.store.read(self.key)
        port['claim']='f'*32
        with self.assertRaises(NicConflict):
            self.rt._nic_reconcile(self.key,row,self.journal())
        port['claim']=self.request['operation_id']
        self.rt._nic_reconcile(self.key,row,self.journal())
        self.assertIn('a',self.journal()['nic_attached'])
        self.assertNotIn('nic_pending',self.journal())
        self.drive.assert_called_once()


if __name__ == '__main__':
    unittest.main()

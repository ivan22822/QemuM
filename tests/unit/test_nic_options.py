import unittest
from unittest.mock import Mock
from test_stand_runtime import create, upgrade
from vm_nic_add import options, request_for, NicConflict


class NicOptionsTests(unittest.TestCase):
    def setUp(self):
        self.runtime = Mock()
        row = upgrade(create('Lab', ['a', 'b']))
        self.key = '2' * 32
        row['switches'] = [dict(id=self.key, name='LAN', members=[dict(vm='b', nic='lan')])]
        self.runtime.store.read.return_value = row
        self.runtime.host.config.return_value = dict(launch_profile='tcg', network_adapters=[
            dict(model='virtio-net-pci', mac='52:54:00:11:22:33')])
        self.args = dict(id=row['id'], revision=row['revision'])
        self.state = dict(revision=row['revision'], members=dict(a='stopped', b='stopped'))
        self.runtime.overview.return_value = self.state
        self.plan = dict(vm_id='a', network_id=self.key, model='virtio-net-pci', slot='rp1')

    def test_only_eligible_pair(self):
        result = options(self.runtime, self.args)
        self.assertEqual(result['action'], 'prepare')
        self.assertEqual([x['choice'] for x in result['candidates']], [dict(vm='a', network_id=self.key)])
        self.runtime.host.config.return_value['launch_profile'] = 'whpx'
        self.assertEqual(options(self.runtime, self.args)['action'],'prepare')

    def test_running_without_slot_and_revision_change(self):
        self.state['members']['a'] = 'running'
        self.assertEqual(options(self.runtime, self.args)['action'], 'blocked')
        self.state['revision'] += 1
        with self.assertRaises(NicConflict):
            options(self.runtime, self.args)

    def test_preview_identity_and_recovery_precedence(self):
        self.state['members']['a'] = 'running'
        nic = self.state['nic_hotplug'] = dict(plan=self.plan, state='available')
        add = options(self.runtime, self.args)
        self.assertEqual(add['action'], 'add')
        self.assertEqual(add['mac'], request_for(self.plan, add['operation_id'])['mac'])
        nic.update(state='attached')
        self.assertEqual(options(self.runtime, self.args)['action'], 'blocked')
        nic['remove'] = dict(plan=dict(mac=add['mac']), warning='disconnect')
        remove = options(self.runtime, self.args)
        self.assertEqual((remove['action'], remove['mac'], remove['warning']), ('remove', add['mac'], 'disconnect'))
        nic.update(operation_id=remove['operation_id'], phase='unknown')
        retry = options(self.runtime, self.args)
        self.assertEqual((retry['action'], retry['operation_id']), ('recover', remove['operation_id']))

"""Synthetic cases for the 5A observer. No guest or switch required."""
from pathlib import Path
import sys
import unittest
from unittest.mock import Mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'tools'))
from test_nic_hotplug_live import MAC, removal_state


class RemovalTests(unittest.TestCase):
    def setUp(self):
        self.q = Mock()
        self.q.events = []
        self.q.devices.return_value = {'rp1', 'primary'}
        self.q.call.return_value = [{'devices':[{'qdev_id':'rp1','pci_bridge':{}}]}]
        self.q.network.return_value = 'lanB0: type=stream'

    def observe(self):
        result = removal_state(self.q,'extra0','lanB0',0,True)
        self.q.call.assert_called_once_with('query-pci')
        return result

    def test_guest_refusal(self):
        self.q.events = [dict(event='DEVICE_UNPLUG_GUEST_ERROR',data=dict(device='extra0'))]
        self.assertEqual(self.observe(),'refused')

    def test_foreign_event(self):
        self.q.events = [dict(event='DEVICE_DELETED',data=dict(device='other'))]
        self.q.devices.return_value.add('extra0')
        self.assertEqual(self.observe(),'pending')

    def test_conflicting_mac(self):
        self.q.events = [dict(event='DEVICE_DELETED',data=dict(device='extra0'))]
        self.q.network.return_value += ' macaddr='+MAC
        self.assertEqual(self.observe(),'pending')

    def test_backend_missing(self):
        self.q.network.return_value = ''
        self.assertEqual(self.observe(),'unknown')

    def test_changed_process(self):
        self.assertEqual(removal_state(self.q,'extra0','lanB0',0,False),'stale')
        self.assertFalse(self.q.mock_calls)


if __name__ == '__main__':
    unittest.main()

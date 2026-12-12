from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0,str(Path(__file__).resolve().parents[2]/'src/backend'))
from vm_hot_network import RelayControl, RelayOutcomeUnknown
from vm_switch import SwitchError


class HotRelayControlTests(unittest.TestCase):
    def setUp(self):
        self.control=RelayControl('.')
        self.record={'port':15000}
        self.operation='1'*32
        self.destination=dict(network='2'*32,kind='switch',port=15001,pid=23,created=999)
        self.old=dict(epoch=2,operation='3'*32,target=None)
        self.new=dict(epoch=3,operation=self.operation,target=self.destination,connected=True)

    def simulate(self,*actions):
        self.enterContext(patch.object(self.control,'check',return_value=True))
        return self.enterContext(patch('vm_hot_network.pipe_call',side_effect=actions))

    def move(self):
        return self.control.move(self.record,self.operation,2,self.destination)

    def test_confirmed_result(self):
        transport=self.simulate(dict(port=15000,result='applied',route=self.new))
        self.assertEqual(self.move(),self.new)
        transport.assert_called_once_with(self.record,dict(action='relay-move',operation=self.operation,
                                                           epoch=2,target=self.destination))

    def test_lost_reply_uses_observed_result_without_resending(self):
        transport=self.simulate(SwitchError('timeout'),dict(port=15000,route=self.new))
        self.assertEqual(self.move(),self.new)
        self.assertEqual([call.args[1]['action'] for call in transport.call_args_list],['relay-move','status'])

    def test_confirmed_rejection(self):
        self.simulate(SwitchError('target unavailable'),dict(port=15000,route=self.old))
        with self.assertRaisesRegex(SwitchError,'target unavailable'):
            self.move()

    def test_unknown_when_status_unavailable(self):
        self.simulate(SwitchError('timeout'),SwitchError('status unavailable'))
        with self.assertRaises(RelayOutcomeUnknown):
            self.move()

    def test_unknown_when_route_different(self):
        self.simulate(SwitchError('timeout'),dict(port=15000,route=dict(self.new,target=None)))
        with self.assertRaises(RelayOutcomeUnknown):
            self.move()

    def test_bad_reply_reconciled_without_resending(self):
        transport=self.simulate(dict(port=15000,result='applied',route=self.old),dict(port=15000,route=self.new))
        self.assertEqual(self.move(),self.new)
        self.assertEqual(transport.call_count,2)

    def test_lost_reply_keeps_disconnected_commit_distinct_from_live_link(self):
        state=dict(self.new,connected=False,guest_connected=True)
        transport=self.simulate(SwitchError('timeout'),dict(port=15000,route=state))
        observed=self.move()
        self.assertEqual(observed,state)
        self.assertEqual([c.args[1]['action'] for c in transport.call_args_list],['relay-move','status'])

    def test_restart_reads_surviving_relay_without_replaying_move(self):
        fresh=RelayControl('.')
        state=dict(self.new,guest_connected=True)
        with patch.object(fresh,'check',return_value=True) as check, \
                patch('vm_hot_network.pipe_call',return_value=dict(port=15000,route=state)) as transport:
            self.assertEqual(fresh.status(self.record),state)
            check.assert_called_once_with(self.record)
            transport.assert_called_once_with(self.record,{'action':'status'})

    def test_lost_reply_same_port_reused_by_new_process_is_unknown(self):
        other=dict(self.destination,created=self.destination['created']+1)
        transport=self.simulate(SwitchError('timeout'),dict(port=15000,route=dict(self.new,target=other)))
        with self.assertRaises(RelayOutcomeUnknown):
            self.move()
        self.assertEqual(transport.call_count,2)


class FailedClaimCleanupTests(unittest.TestCase):
    def release(self, *ports):
        from vm_switch import Manager
        manager=Manager('.')
        with patch.object(manager,'check',return_value=True), patch.object(
                manager,'status',side_effect=[dict(ports=[port]) for port in ports]), patch(
                'vm_switch.pipe_call',side_effect=[SwitchError('port-connected'),{}]) as send:
            manager.claim({},0,dict(pid=10,created=200),'a'*32,release=True)
            return send.call_args_list

    def test_release_waits_for_eof(self):
        calls=self.release(dict(claim='a'*32,connected=True),dict(claim='a'*32,connected=False))
        self.assertEqual(len(calls),2)
        self.assertEqual(calls[0],calls[1])

    def test_release_leaves_successor_untouched(self):
        calls=self.release(dict(claim='b'*32,connected=True))
        self.assertEqual(len(calls),1)

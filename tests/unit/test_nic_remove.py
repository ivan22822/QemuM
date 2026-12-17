"""5B removal boundaries and QMP event ordering, no installed profiles."""
import io
import json
from unittest import TestCase
from unittest.mock import Mock,patch
import test_nic_operations as fixtures
import vm
from vm_backend import Service
from vm_nic_remove import Removal, preview
from vm_nic_hotplug import NicConflict


class Events(TestCase):
    def event(self,first,kind):
        extra=dict(event=kind,data=dict(device='extra'))
        reply={'return':{},'id':'device_del'}
        messages=[dict(QMP={}),{'return':{},'id':'qmp_capabilities'},
                  {'return':dict(name='a'),'id':'query-name'},
                  dict(event='DEVICE_DELETED',data=dict(device='primary'))]
        messages.extend([extra,reply] if first else [reply,extra])
        stream=io.BytesIO(b''.join(json.dumps(x).encode()+b'\n' for x in messages))
        with patch('vm.socket.create_connection') as connect:
            sock=connect.return_value.__enter__.return_value
            sock.recv.side_effect=stream.read
            self.assertEqual(vm.qmp_command('a',12345,'device_del',dict(id='extra'),unplug_event=True),kind)
            self.assertEqual(sock.sendall.call_count,3)

    def test_before_reply(self):
        self.event(True,'DEVICE_DELETED')

    def test_deletion_after_reply(self):
        self.event(False,'DEVICE_DELETED')

    def test_guest_error_before_reply(self):
        self.event(True,'DEVICE_UNPLUG_GUEST_ERROR')

    def test_guest_error_after_reply(self):
        self.event(False,'DEVICE_UNPLUG_GUEST_ERROR')


class Remove(TestCase):
    def setUp(self):
        f=self.f=fixtures.OperationTests()
        f.setUp()
        f.host.switch_manager.return_value.helper='fixture.exe'
        self.addCleanup(f.doCleanups)
        f.call()
        self.service=Service.__new__(Service)
        self.service.stand_runtime=f.rt
        self.id='7'*32
        self.journal=f.journal()
        self.journal['nic_slot']=dict(vm='a',network_id='2'*32,port_id=2,network_name='LAN')
        self.journal['nic_operations']['1'*32]['relay']=dict(port=12345,pending=False)
        f.rt._journal(f.key,self.journal)
        offer=preview(f.rt.store.read(f.key),self.journal)
        self.args=dict(plan=offer['plan'],confirm=offer['plan']['mac'],operation_id=self.id)
        self.assertIn(self.args['confirm'],offer['warning'])
        self.assertIn('LAN',offer['warning'])

    def test_wrong_mac_and_primary(self):
        with self.assertRaises(NicConflict):
            self.service.stand_nic_remove(dict(self.args,confirm='other'))
        with self.assertRaises(NicConflict):
            self.service.stand_nic_remove(dict(self.args,plan=dict(self.args['plan'],device_id='primary')))
        self.assertNotIn('nic_pending',self.f.journal())

    def test_refused(self):
        with patch.object(Removal,'assert_attached'),patch.object(Removal,'unplug',return_value='DEVICE_UNPLUG_GUEST_ERROR'),patch.object(Removal,'finish_cleanup') as clean:
            result=self.service.stand_nic_remove(self.args)
            self.assertEqual(result['state'],'refused')
            self.assertIn('a',self.f.journal()['nic_attached'])
            clean.assert_not_called()

    def test_timeout_keeps_reservation(self):
        with patch.object(Removal,'assert_attached'),patch.object(Removal,'unplug',side_effect=TimeoutError()),patch('vm_nic_remove.vacant',side_effect=NicConflict('occupied')),patch.object(Removal,'finish_cleanup') as clean:
            self.assertEqual(self.service.stand_nic_remove(self.args)['state'],'removal_pending')
            self.assertEqual(self.f.journal()['nic_pending'],self.id)
            clean.assert_not_called()

    def test_reopen_and_cleanup_once(self):
        f=self.f
        def cleanup():
            f.port.update(connected=False,authorized=False,claim=None)
            return 'detached'
        with patch.object(Removal,'assert_attached'),patch.object(Removal,'unplug',return_value='DEVICE_DELETED') as unplug,patch('vm_nic_remove.vacant'):
            with patch.object(Removal,'finish_cleanup',side_effect=InterruptedError()):
                with self.assertRaises(InterruptedError):
                    self.service.stand_nic_remove(self.args)
            f.reopen()
            self.service.stand_runtime=f.rt
            self.assertEqual(f.journal()['nic_operations'][self.id]['state'],'device_absent')
            recover=dict(id=f.key,operation_id=self.id,confirm=self.id)
            with patch.object(f.rt,'_nic_observe',return_value='unknown'),patch.object(Removal,'finish_cleanup',side_effect=cleanup) as clean:
                result=self.service.stand_nic_recover(recover)
                self.assertEqual(result['state'],'detached')
                self.assertEqual(result,self.service.stand_nic_remove(self.args))
                with self.assertRaises(NicConflict):
                    self.service.stand_nic_recover(recover)
                clean.assert_called_once()
            unplug.assert_called_once()

    def test_late_cleanup_preserves_new_owner(self):
        removal=Removal(self.f.rt,self.args)
        removal.prepare(self.f.rt.store.read(self.f.key),self.journal)
        self.f.port['claim']='8'*32
        removal.control=Mock()
        with patch('vm_nic_remove.vacant',return_value=''):
            with self.assertRaises(NicConflict):
                removal.finish_cleanup()
        self.assertFalse(removal.control.mock_calls)
        self.f.host.switch_manager.return_value.claim.assert_not_called()

    def test_restart_before_submission_cancels_intent(self):
        with patch.object(Removal,'assert_attached',side_effect=InterruptedError()):
            with self.assertRaises(InterruptedError):
                self.service.stand_nic_remove(self.args)
        self.f.reopen()
        self.service.stand_runtime=self.f.rt
        with patch.object(Removal,'assert_attached'),patch.object(Removal,'unplug') as unplug,patch.object(self.f.rt,'_nic_observe',return_value='unknown'):
            result=self.service.stand_nic_recover(dict(id=self.f.key,operation_id=self.id,confirm=self.id))
            self.assertEqual(result['state'],'refused')
            self.assertIn('a',self.f.journal()['nic_attached'])
            unplug.assert_not_called()

    def test_late_completion_after_timeout(self):
        with patch.object(Removal,'assert_attached'),patch.object(Removal,'unplug',side_effect=TimeoutError()) as unplug,patch('vm_nic_remove.vacant',side_effect=NicConflict('pending')):
            self.assertEqual(self.service.stand_nic_remove(self.args)['state'],'removal_pending')
            self.f.reopen()
            self.service.stand_runtime=self.f.rt
            with patch.object(self.f.rt,'_nic_observe',return_value='unknown'),patch.object(Removal,'finish_cleanup',return_value='detached'):
                result=self.service.stand_nic_recover(dict(id=self.f.key,operation_id=self.id,confirm=self.id))
                self.assertEqual(result['state'],'detached')
            unplug.assert_called_once()

    def test_lost_final_write_reconciles_without_resending(self):
        def finish():
            self.f.port.update(connected=False,authorized=False,claim=None)
        original=self.f.rt._journal
        def write(key,value=None):
            if value is not None and value['nic_operations'][self.id]['state']=='detached':
                raise PermissionError('locked')
            return original(key,value)
        with patch.object(Removal,'assert_attached'),patch.object(Removal,'unplug',return_value='DEVICE_DELETED') as unplug,patch('vm_nic_remove.vacant'),patch.object(Removal,'finish_cleanup',side_effect=finish):
            with patch.object(self.f.rt,'_journal',side_effect=write),self.assertRaises(PermissionError):
                self.service.stand_nic_remove(self.args)
            self.f.reopen()
            self.service.stand_runtime=self.f.rt
            with patch.object(self.f.rt,'_nic_observe',return_value='detached'):
                result=self.service.stand_nic_remove(self.args)
                self.assertEqual(result['reason'],'reconciled')
                self.assertFalse(self.f.journal()['nic_attached'])
            unplug.assert_called_once()

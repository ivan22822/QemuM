from copy import deepcopy
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock,patch

import vm
from vm_live_nic import MODELS, cold, change, describe, read, write, operate, check_front
from vm_nic_hotplug import epoch

MAC='52:54:00:11:22:33'


class Managed(unittest.TestCase):
    def setUp(self):
        temp=tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root=Path(temp.name)
        self.data=dict(disk_path='fixture.qcow2',disk_format='qcow2',iso_path='',ram_mb=256,cores=1,
                       qmp_port=19100,launch_profile='tcg',network_adapters=[
                           dict(id='lan',model=MODELS[0],mac=MAC,type='user',restrict=True)])
        self.owner=dict(pid=13,created=123)
        _,(self.path,self.state)=cold(self.root,'test',self.data,self.data)
        self.run=self.state['run']
        self.run['epoch']=epoch(self.owner)
        self.cards=self.run['cards']
        self.calls=[]
        self.device=dict(driver=MODELS[0],mac=MAC,netdev='lan',id='qmnic1')

    def query(self,cmd,p=None):
        self.calls.append(cmd)
        if cmd=='qom-list':
            return [dict(name=self.device['id'],type='child<'+self.device['driver']+'>')] if self.device else []
        if cmd=='qom-get':return self.device[p['property']]
        if cmd=='qom-list-types':return [dict(name=m) for m in MODELS]
        if cmd=='device_del':
            self.device=None
            return 'DEVICE_DELETED'
        if cmd=='device_add':self.device=p
        return {}

    def send(self,op,**kwargs):
        args=dict(index=1,action=op,mac=MAC,confirm=MAC,last=True)
        args.update(kwargs)
        return change(self.path,self.state,args,self.query,None,None,None,'test',self.owner)

    def test_accelerators_and_scopes(self):
        for profile in ('whpx','whpx-compatible','whpx-windows','whpx-qemu64','whpx-cpu-limited','auto','tcg'):
            for scope in ('','a'*32):
                data=dict(self.data,launch_profile=profile)
                before=deepcopy(data)
                net,(_,state)=cold(self.root,'test',data,data,scope)
                cmd=vm.build_args('test',data,accelerator='whpx' if profile=='auto' else profile,managed_network=net)
                self.assertEqual(state['run']['count'],8)
                self.assertEqual(state['run']['scope'],scope)
                self.assertEqual(cmd.count('-netdev'),1)
                self.assertTrue(any('id=qmnic1' in x and 'bus=qmport1' in x for x in cmd))
                self.assertEqual(before,data)

    def test_legacy_defaults_and_empty_profile(self):
        for disk,iso,model in [('test.qcow2','','virtio-net-pci'),('','test.iso','e1000e')]:
            data=dict(self.data,disk_path=disk,iso_path=iso)
            del data['network_adapters']
            before=deepcopy(data)
            net,(_,state)=cold(self.root,'legacy',data,data)
            card=state['run']['cards']['1']
            self.assertEqual((card['id'],card['model']),('net0',model))
            self.assertEqual(net.count('-netdev'),1)
            again,(_,second)=cold(self.root,'legacy',data,data)
            self.assertEqual(card['mac'],second['run']['cards']['1']['mac'])
            self.assertEqual(again,net)
            self.assertEqual(data,before)
            empty=dict(data,network_adapters=[])
            net,(_,state)=cold(self.root,'empty',empty,empty)
            self.assertNotIn('-netdev',net)
            self.assertEqual(state['run']['cards'],{})

    def test_manual_topology_and_unknown_model(self):
        manual=dict(self.data,extra_args=['-device','pcie-root-port,id=custom'])
        self.assertEqual(cold(self.root,'test',manual,manual),(None,None))
        other=dict(self.data,network_adapters=[dict(id='other',model='vmxnet3')])
        args,(_,state)=cold(self.root,'test',other,other)
        self.assertIn('vmxnet3,netdev=other',args)
        self.assertEqual(state['run']['cards'],{})

    def test_last_card_and_invalid_requests_do_not_unplug(self):
        for args in (dict(last=False),dict(confirm='wrong'),dict(index=9),dict(mac='wrong')):
            with self.assertRaises(ValueError):self.send('remove',**args)
        with self.assertRaises(ValueError):self.send('replace',model='other')
        with self.assertRaises(ValueError):self.send('nat',target='external')
        self.assertNotIn('device_del',self.calls)
        self.assertNotIn('netdev_add',self.calls)

    def test_unknown_unplug_reopens_and_never_resends(self):
        real=self.query
        def lose(cmd,p=None):
            result=real(cmd,p)
            if cmd=='device_del':raise TimeoutError()
            return result
        with patch.object(self,'query',lose):
            with self.assertRaises(TimeoutError):self.send('remove')
        _,self.state=read(self.root,'test')
        with self.assertRaises(ValueError):self.send('remove')
        self.send('reconcile')
        self.assertFalse(self.state['run']['cards']['1']['present'])
        self.assertEqual(self.calls.count('device_del'),1)

    def test_refusal_keeps_original(self):
        real=self.query
        with patch.object(self,'query',lambda cmd,p=None:'DEVICE_UNPLUG_GUEST_ERROR' if cmd=='device_del' else real(cmd,p)):
            self.send('replace',model='e1000',save=True)
        self.assertEqual(self.cards['1']['model'],MODELS[0])
        self.assertNotIn('profiles',self.state)

    def test_failed_replace_restores_previous_front(self):
        real=self.query
        def reject(cmd,p=None):
            if cmd=='device_add' and p['driver']=='e1000':raise ValueError('QMP device_add failed: fixture')
            return real(cmd,p)
        with patch.object(self,'query',reject):self.send('replace',model='e1000',save=True)
        self.assertTrue(check_front(real,self.cards['1'],False))
        self.assertEqual(self.device['driver'],MODELS[0])
        self.assertNotIn('profiles',self.state)

    def test_persist_and_scope(self):
        self.send('replace',model='e1000',save=True)
        self.assertEqual(self.device['bus'],'qmlegacy')
        self.assertEqual(self.device['mac'],MAC)
        self.send('remove')
        item=dict(id='test',epoch=epoch(self.owner),cards=[dict(id='lan',model=MODELS[0],label='LAN')])
        describe(self.root,item,self.data)
        self.assertFalse(item['cards'][0]['present'])
        self.assertEqual(item['cards'][0]['next_model'],'e1000')
        for scope,model in [('', 'e1000'),('a'*32,MODELS[0])]:
            _,(_,state)=cold(self.root,'test',self.data,self.data,scope)
            c=state['run']['cards']['1']
            self.assertTrue(c['present'])
            self.assertEqual(c['model'],model)
        self.send('save',save=True)
        args,(_,state)=cold(self.root,'test',self.data,self.data)
        self.assertFalse(state['run']['cards']['1']['present'])
        self.assertFalse(any('id=qmnic1' in x for x in args))

    def test_failed_preference_write_preserves_live_result(self):
        def fail_preferences(path,data):
            if 'profiles' in data:raise PermissionError('blocked')
            write(path,data)
        with patch('vm_live_nic.write',side_effect=fail_preferences):
            result=self.send('replace',model='e1000',save=True)
        self.assertIn('save_error',result)
        _,self.state=read(self.root,'test')
        self.assertNotIn('profiles',self.state)
        self.assertNotIn('pending',self.state['run'])
        self.assertEqual(self.state['run']['cards']['1']['model'],'e1000')
        self.send('save',save=True)
        self.assertEqual(self.calls.count('device_add'),1)
        self.assertEqual(self.calls.count('device_del'),1)

    @unittest.skipUnless(vm.os.name=='nt','Windows file sharing')
    def test_two_independent_saves_under_real_file_lock(self):
        self.cards['1']['present']=False
        self.cards['2']=dict(self.cards['1'],index=2,id='aux',mac=MAC[:-1]+'4')
        self.device=None
        write(self.path,self.state)
        original=self.path.read_bytes()
        with self.path.open('rb'):
            for key,card in self.cards.items():
                with self.assertRaisesRegex(ValueError,'сохранение'):
                    self.send('save',save=True,index=int(key),mac=card['mac'])
                self.assertEqual(self.path.read_bytes(),original)
        for key in ('2','1'):
            _,self.state=read(self.root,'test')
            self.send('save',save=True,index=int(key),mac=self.cards[key]['mac'])
            prefs=read(self.root,'test')[1]['profiles']['']['cards']
            self.assertEqual(set(prefs),{'2'} if key=='2' else {'2','1'})
        self.assertNotIn('device_del',self.calls)
        self.assertNotIn('device_add',self.calls)

    @unittest.skipUnless(vm.os.name=='nt','Windows mutex')
    def test_concurrent_requests_for_distinct_adapters(self):
        from concurrent.futures import ThreadPoolExecutor
        service=Mock()
        service.name.return_value='test'
        service.stand_runtime.root=self.root
        service.stand_runtime.host.identity.return_value=self.owner
        self.cards['2']=dict(self.cards['1'],index=2,id='aux',mac=MAC[:-1]+'4')
        write(self.path,self.state)
        args=dict(vm_epoch=self.run['epoch'],revision=self.run['revision'],action='cable',index=1,mac=MAC)
        second=dict(args,index=2,mac=self.cards['2']['mac'])
        calls=[]
        def qmp(name,port,cmd,p=None,**kw):
            if cmd=='query-status':return dict(running=True)
            calls.append(p['name'])
            if len(calls)==1:
                with self.assertRaisesRegex(ValueError,'выполняется операция'):
                    pool.submit(operate,service,second).result(timeout=5)
        with patch.object(vm,'ROOT',self.root),patch.object(vm,'load',return_value=self.data),patch.object(vm,'qmp_command',qmp),patch('vm_live_nic.check_front',return_value=True),ThreadPoolExecutor(1) as pool:
            operate(service,args)
            with self.assertRaisesRegex(ValueError,'изменились'):operate(service,second)
            run=read(self.root,'test')[1]['run']
            self.assertFalse(run['cards']['1']['cable'])
            self.assertTrue(run['cards']['2']['cable'])
            retry=dict(second,revision=run['revision'])
            with self.assertRaisesRegex(ValueError,'последнего канала'):operate(service,retry)
            operate(service,dict(retry,last=True))
        self.assertEqual(calls,['qmnic1','qmnic2'])

    def test_route_requires_current_revision_and_present_device(self):
        from vm_live_nic import check_route
        self.run['scope']='lab'
        write(self.path,self.state)
        args=(self.root,'test','lab',self.owner,'lan')
        rev=self.run['revision']
        check_route(*args,rev)
        with self.assertRaises(ValueError):check_route(*args,'stale')
        self.run['pending']=dict(index=1)
        write(self.path,self.state)
        with self.assertRaisesRegex(ValueError,'сверь'):check_route(*args,None)
        self.run.pop('pending')
        self.cards['1']['present']=False
        write(self.path,self.state)
        with self.assertRaisesRegex(ValueError,'снята'):check_route(*args,rev)
        check_route(self.root,'test','lab',self.owner,'legacy',None)

    def test_lost_reply_forgets_only_affected_guest_ip(self):
        from contextlib import nullcontext
        service=Mock()
        service.name.return_value='test'
        service.stand_runtime.root=self.root
        service.stand_runtime.host.identity.return_value=self.owner
        service.guest_addresses={('test',MAC):1,('test','other'):2,('neighbor',MAC):3}
        write(self.path,self.state)
        args=dict(vm_epoch=self.run['epoch'],revision=self.run['revision'],index=1,action='remove')
        with patch('vm_runtime.vm_lock',return_value=nullcontext()),patch('vm.load',return_value=self.data),patch('vm.qmp_command',return_value=dict(running=True)),patch('vm_live_nic.change',side_effect=TimeoutError()):
            with self.assertRaises(TimeoutError):operate(service,args)
        self.assertEqual(service.guest_addresses,{('test','other'):2,('neighbor',MAC):3})

    def test_stale_epoch_and_revision(self):
        from contextlib import nullcontext
        service=Mock()
        service.name.return_value='test'
        service.stand_runtime.root=self.root
        service.stand_runtime.host.identity.return_value=self.owner
        write(self.path,self.state)
        with patch('vm_runtime.vm_lock',return_value=nullcontext()),patch('vm.load',return_value=self.data),patch('vm.qmp_command') as query:
            for stamp,rev in [('bad',self.run['revision']),(epoch(self.owner),'bad')]:
                with self.assertRaises(ValueError):operate(service,dict(vm_epoch=stamp,revision=rev))
            query.assert_not_called()

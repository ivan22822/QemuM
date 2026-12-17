"""Build 9 delta only. Synthetic transport and temp roots, no Windows claims."""
import base64
from contextlib import nullcontext
from copy import deepcopy
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock,patch

from test_stand_runtime import FakeHost,Runtime,Store,create,upgrade,fingerprint
from vm_network_plan import layout,initial,forwards,restore_slots,save_slot
from vm_stand_hot import HotSession,RelayOutcomeUnknown
from vm_hot_network import RelayControl
from vm_nic_add import selection,request_for
from vm_nic_hotplug import execute,epoch
from vm_nic_remove import preview
from vm_guest_network import NetworkAgent,HELPER
from guest_renew_dhcp4 import candidate
from vm_dashboard import snapshot
from vm_backend import Service

A,B,V,W='1'*32,'2'*32,'3'*32,'4'*32
MAC='52:54:00:11:22:33'


def lab():
    host=FakeHost()
    row=upgrade(create('Lab',['a','b']))
    row.update(schema_version=5,multicast=[],switches=[
        dict(id=A,name='A',members=[dict(vm=n,nic='lan') for n in row['order']]),
        dict(id=B,name='B',segments=[dict(id=V,name='users',vlan=10),dict(id=W,name='lab',vlan=20)],
             members=[dict(vm=n,nic='aux',mode='access',segments=[V]) for n in row['order']])])
    for i,name in enumerate(row['order']):
        data=host.data[name]
        data.update(launch_profile='tcg')
        data['network_adapters'][0]['model']='virtio-net-pci'
        data['network_adapters'].append(dict(id='aux',model='virtio-net-pci',type='user',mac=MAC[:-1]+str(i)))
    return row,host


class RelayExit(unittest.TestCase):
    def test_exit_during_image_lookup_is_distinct_from_unknown_owner(self):
        import hashlib
        from vm_switch import Manager,SwitchError
        with tempfile.TemporaryDirectory() as tmp:
            helper=Path(tmp)/'helper.exe'
            helper.write_bytes(b'fixture')
            manager=Manager(tmp,helper)
            record=dict(pid=123,created=111,protocol=1,run_id=A,pipe='qemum-switch-'+A,
                        executable=str(helper.resolve()),sha256=hashlib.sha256(b'fixture').hexdigest())
            for exit_code in (0,None):
                with patch('vm_switch.ProcessWatcher') as constructor:
                    watcher=constructor.return_value
                    watcher.creation_time=111
                    watcher.poll.side_effect=[None,exit_code]
                    watcher.kernel.QueryFullProcessImageNameW.return_value=0
                    if exit_code is None:
                        with self.assertRaises(SwitchError):manager.check(record)
                    else:self.assertFalse(manager.check(record))
                    constructor.assert_called_once_with(123)
                    watcher.close.assert_called_once()


class PendingOwnership(unittest.TestCase):
    def test_only_affected_machine_can_recover(self):
        from vm_dashboard import populate
        journal=dict(nic_pending='op',nic_operations={'op':dict(state='device_absent',
                     request=dict(vm_id='a',slot='rp2',device_id='nic2'))})
        for name in ('a','b'):
            item=dict(id=name,cards=[],slots=[])
            populate(None,{},journal,item)
            if name=='a':
                self.assertEqual((item['pending'],item['pending_slot'],item['pending_phase']),
                                 ('op','rp2','device_absent'))
            else:
                self.assertNotIn('pending',item)
                self.assertEqual(item['slot_blocked'],'a')


class Planning(unittest.TestCase):
    def test_multi_card_vlan_and_two_slots(self):
        row,host=lab()
        before=deepcopy(host.data)
        plan=layout(row,host.data)
        self.assertEqual(len(plan['routes']),4)
        self.assertEqual(len(plan['slots']),4)
        ports=[(t['network'],t['index']) for r in plan['routes'].values() for t in r['targets'].values()]
        ports.extend((s['network_id'],s['port_id']) for s in plan['slots'])
        self.assertEqual(len(set(ports)),len(ports))
        self.assertEqual(plan['routes']['a/lan']['targets'][W]['vlan'],20)
        self.assertEqual(host.data,before)

    def test_no_trunk_routes_on_whpx(self):
        row,host=lab()
        row['switches'][1]['members'][0]['mode']='trunk'
        host.data['b']['launch_profile']='whpx'
        plan=layout(row,host.data)
        self.assertEqual(set(plan['routes']),{'a/lan','b/lan','b/aux'})
        self.assertEqual({s['vm'] for s in plan['slots']},{'a','b'})

    def test_actual_plan_auto_and_release(self):
        row,host=lab()
        host.switch_manager=Mock()
        with tempfile.TemporaryDirectory() as root,patch('vm_stands.vm_lock',return_value=nullcontext()):
            root=Path(root).resolve()
            rt=Runtime(root,host)
            row=Store(root).save(row,0)
            try:
                public=rt.make_plan(row['id'])
                self.assertEqual(len(public['prepared']),4)
                value=rt.plans[public['id']]
                sockets=list(value['leases'].values())
                self.assertEqual(len(sockets),len(public['ports'])+4)
                self.assertEqual(len(set(h.getsockname()[1] for h in sockets)),len(sockets))
                rt.discard(public['id'])
                self.assertTrue(all(h.fileno()==-1 for h in sockets))
            finally:rt.close()

    def test_forward_restore_is_scoped_to_adapter_and_unchanged_rules(self):
        row,host=lab()
        nic=host.data['a']['network_adapters'][0]
        rules=['tcp:127.0.0.1:2200-:22','udp:127.0.0.1:5300-:53']
        nic['hostfwd']=rules+['udp:127.0.0.1:8000-10.0.2.20:80']
        route=layout(row,host.data)['routes']['a/lan']
        self.assertEqual((route['rules'],route['dropped']),(rules,1))
        saved=dict(choice='external',mac=route['mac'],rules=rules,cable=False)
        journal=dict(saved_routes={'a/lan':saved})
        self.assertEqual(initial(journal,route),('external',False))
        changed=deepcopy(route)
        changed['rules'].pop()
        with self.assertRaisesRegex(ValueError,'пробросы'):initial(journal,changed)
        saved['mac']='52:54:00:00:00:ff'
        self.assertEqual(initial(journal,route),(A,True))

    def test_incompatible_forward_excluded(self):
        rules=['tcp:127.0.0.1:2200-:22','udp::8080-:80','tcp:127.0.0.1:4500-10.0.2.20:4500']
        self.assertEqual(forwards(dict(hostfwd=rules)),([rules[0]],2))


class Route(unittest.TestCase):
    def setUp(self):
        row,host=lab()
        route=layout(row,host.data)['routes']['a/lan']
        route.update(relay=dict(run_id='5'*32),choice=A,route=dict(operation=V,epoch=1,target={'kind':'switch'}))
        self.journal=dict(routes={'a/lan':route},switches={
            k:dict(pid=9,created=111,ports=list(range(10000,10020)),run_id=W) for k in (A,B)})
        self.runtime=Mock()
        self.runtime.root=Path('.')
        self.manager=self.runtime.host.switch_manager.return_value
        self.manager.helper='x'
        self.state=dict(route['route'],guest_connected=True,connected=True,cable=True,cable_epoch=0)
        self.manager.status.return_value=dict(ports=[dict(connected=True,claim=V,access_vlan=None)]+
            [dict(connected=False,access_vlan=20) for _ in range(19)])
        self.session=HotSession(self.runtime,row,self.journal,route)
        self.control=self.session.control=Mock()
        self.control._matches=RelayControl._matches
        self.control.status.return_value=self.state
        self.args=dict(run='5'*32,operation=V,epoch=1,cable_epoch=0,endpoint=route['endpoint'])

    def test_reopen_after_applied_no_second_move(self):
        destination=dict(kind='switch',network=B)
        self.session.hot['intent']=dict(choice=W,operation=B,previous=V,epoch=1,target=destination,run=W)
        self.state.update(epoch=2,operation=B,target=destination)
        port=self.manager.status.return_value['ports'][self.session.ports[W]]
        port.update(connected=True,claim=B)
        with self.assertRaises(RelayOutcomeUnknown):self.session.apply(dict(self.args,target=A))
        self.assertEqual(self.session.apply({})['choice'],W)
        self.assertEqual(self.session.apply({})['epoch'],2)
        self.control.move.assert_not_called()
        self.control.launch.assert_not_called()

    def test_reject_retains_old_connection(self):
        self.manager.claim.side_effect=[ValueError('busy'),None]
        with self.assertRaisesRegex(ValueError,'Отказ.*A'):
            self.session.apply(dict(self.args,target=W))
        self.assertNotIn('intent',self.session.hot)
        self.assertEqual(self.session.hot['choice'],A)
        self.control.move.assert_not_called()

    def test_lost_reply_and_status_fence(self):
        self.control.move.side_effect=TimeoutError()
        self.control.status.side_effect=[self.state,TimeoutError(),TimeoutError()]
        with self.assertRaises(RelayOutcomeUnknown):self.session.apply(dict(self.args,target=W))
        with self.assertRaises(RelayOutcomeUnknown):self.session.apply(dict(self.args,target=W))
        self.assertEqual(self.control.move.call_count,1)

    def test_cable_saved_without_relay_move(self):
        new=dict(self.state,cable=False,cable_epoch=1)
        self.control._command.return_value=dict(route=new)
        self.runtime._journal.side_effect=PermissionError('locked')
        reply=self.session.apply(dict(self.args,up=False,save=True))
        self.assertEqual(reply['save_error'],'locked')
        self.assertFalse(reply['cable'])
        self.runtime._journal.side_effect=None
        self.control.status.return_value=new
        self.assertFalse(self.session.apply(dict(self.args,save_only=True,cable_epoch=1))['saved_cable'])
        self.assertEqual(self.control._command.call_count,1)
        self.control.move.assert_not_called()
        self.assertEqual(initial(self.journal,self.session.hot),(A,False))

    def test_external_and_stale_blocked_before_launch(self):
        for args in (dict(self.args,target='external'),dict(self.args,target=W,epoch=0),
                     dict(self.args,target=W,endpoint=dict(vm='a',nic='aux'))):
            with self.assertRaises(ValueError):self.session.apply(args)
        self.control._command.assert_not_called()
        self.control.move.assert_not_called()


class Slots(unittest.TestCase):
    def test_two_cards_and_cold_restore(self):
        row,host=lab()
        owner=dict(pid=101,created=202)
        host.active['a']=owner
        slots=layout(row,host.data)['slots'][:2]
        journal=dict(owned=dict(a=dict(identity=owner,config_hash=host.config_hash('a'))),
                     topology=fingerprint(row),switches={A:dict(run_id=B)},nic_slots=slots)
        rt=Mock()
        rt.host=host
        rt.store.read.return_value=row
        rt._journal.return_value=journal
        for slot,op in zip(slots,[V,W]):
            plan=selection(row,journal,slot)
            req=request_for(plan,op)
            def drive(step):
                for phase in ('reserved','backend_ready','attached'):step(phase)
            execute(journal,req,{k:v for k,v in req.items() if k!='operation_id'},owner,lambda x:None,drive,None)
            self.assertEqual(preview(row,journal,slot)['plan']['mac'],req['mac'])
        self.assertEqual(set(journal['nic_attached']),{'a','a/rp2'})
        with patch('vm_runtime.vm_lock',return_value=nullcontext()):
            save_slot(rt,dict(id=row['id'],operation_id=W,vm_epoch=epoch(owner),confirm=req['mac']))
        journal['nic_attached'].clear()
        rt._nic_operation.return_value=dict(state='attached')
        restore_slots(rt,row,journal,'a')
        restored=rt._nic_operation.call_args.args[0]
        self.assertEqual((restored['slot'],restored['mac']),('rp2',req['mac']))
        self.assertNotEqual(restored['operation_id'],W)
        self.assertEqual(rt._nic_operation.call_count,1)


class Guest(unittest.TestCase):
    def test_static_mixed_and_wrong_mac_untouched(self):
        ip=dict(family='inet',local='10.1.1.10',dynamic=True)
        iface=dict(ifindex=2,address=MAC,addr_info=[ip])
        lease=lambda i:'ADDRESS=10.1.1.10\nSERVER_ADDRESS=10.1.1.1'
        self.assertEqual(candidate([iface],MAC,lease),2)
        self.assertIsNone(candidate([iface],MAC[:-1]+'1',lease))
        self.assertIsNone(candidate([iface],MAC,lambda i:'ADDRESS=10.1.1.11'))
        self.assertIsNone(candidate([dict(iface,addr_info=[ip,ip])],MAC,lease))
        ip['dynamic']=False
        self.assertIsNone(candidate([iface],MAC,lease))

    def test_renew_only_fixed_helper_and_mac(self):
        agent=NetworkAgent.__new__(NetworkAgent)
        agent.enabled=agent.required
        agent._exchange=Mock(side_effect=[dict(pid=7),{'exited':True,'exitcode':0,
                     'out-data':base64.b64encode(('requested '+MAC+'\n').encode()).decode()}])
        with self.assertRaises(ValueError):agent.renew(MAC)
        agent.enabled=agent.required|{'guest-exec','guest-exec-status'}
        agent.renew(MAC)
        self.assertEqual(agent._exchange.call_args_list[0].args[1],{'path':HELPER,'arg':[MAC],'capture-output':True})
        self.assertEqual(agent._exchange.call_count,2)

    def test_power_rejects_stale_epoch(self):
        service=Service.__new__(Service)
        service.stand_runtime=Mock()
        service.stand_runtime.host.identity.return_value=dict(pid=5,created=6)
        service.query=Mock()
        with patch('vm_backend.vm_lock',return_value=nullcontext()),patch('vm.load',return_value={}),patch('vm_nic_hotplug.vm_guard'):
            with self.assertRaisesRegex(ValueError,'запуск'):
                service.control(dict(name='a',action='toggle',vm_epoch='old'))
        service.query.assert_not_called()

    def test_active_epoch_counters_and_address(self):
        from vm_dashboard import endpoint
        card = dict(lease='10.1.2.3')
        endpoint(card, ['127.0.0.1', 'invalid'])
        self.assertEqual((card['ip'], card['ip_source']), ('10.1.2.3', 'DHCP'))
        endpoint(card, ['10.2.3.4'])
        self.assertEqual((card['ip'], card['ip_source']), ('10.2.3.4', 'QGA'))
        service = Mock()
        host = FakeHost()
        host.active = dict(a=dict(pid=7, created=9), b=dict(pid=8, created=10))
        service.stand_runtime.host = host
        service.stand_runtime.store.list.return_value = dict(rows=[])
        with patch('vm_dashboard.process_counters', return_value=dict(cpu_ms=345)) as counters:
            rows = snapshot(service, dict(a='running', b='running'), dict(active='a'))['machines']
            counters.assert_called_once_with(7, '9')
            self.assertEqual(rows['a']['activity'], dict(epoch=epoch(host.active['a']), cpu_ms=345))
            self.assertNotIn('activity', rows['b'])

    def test_dashboard_splits_paused_and_unconfirmed(self):
        service=Mock()
        host=FakeHost()
        host.data['a'].update(disk_bus='sata',launch_profile='whpx-windows',autounattend=False,
                              extra_media=[dict(kind='cdrom',path='virtio-win.iso')])
        host.active=dict(a=dict(pid=7,created=9))
        service.stand_runtime.host=host
        service.stand_runtime.store.list.return_value=dict(rows=[])
        result=snapshot(service,dict(a='paused',b='running'),dict(active='a'))
        self.assertEqual(list(result['machines']),['a'])
        self.assertEqual(result['states']['b'],'unavailable')
        self.assertEqual(result['machines']['a']['epoch'],epoch(host.active['a']))
        self.assertTrue(result['machines']['a']['loaded'])
        self.assertEqual(result['machines']['a']['profile'],'whpx-windows')


class Lifecycle(unittest.TestCase):
    def test_auto_stand_start_reopen_cable_stop(self):
        import uuid
        row,host=lab()
        states={}
        relays={}
        class Switch:
            helper='fixture'
            def verify(self):pass
            def start(self,key,ports,persist,**options):
                run=uuid.uuid4().hex
                record=dict(run_id=run,network_id=key,protocol=1,pid=200,created=111,
                    ports=ports,pipe='qemum-switch-'+run,sha256='0'*64,executable='fixture')
                policies=options.get('vlan_ports','').split(';')
                states[key]=[dict(port=p,connected=False,claim=None,authorized=False,
                    access_vlan=int(policies[i][1:]) if key==B else None) for i,p in enumerate(ports)]
                persist(record)
                return record
            def status(self,record):return dict(ports=states[record['network_id']])
            def check(self,record):return record['network_id'] in states
            def claim(self,record,index,relay,op,release=False):
                port=states[record['network_id']][index]
                if port['claim']:raise ValueError('occupied')
                port.update(connected=True,claim=op,authorized=True)
            def stop(self,record):states.pop(record['network_id'])
        class Relay:
            def __init__(self,*args):pass
            def launch(self,port,persist):
                run=uuid.uuid4().hex
                relays[run]=dict(epoch=0,cable_epoch=0,cable=True,operation='0'*32,
                                 connected=False,guest_connected=True)
                persist(dict(run_id=run,port=port))
            def status(self,record):return deepcopy(relays[record['run_id']])
            def authorize(self,record,identity):return self.status(record)
            def move(self,record,op,epoch,target):
                relays[record['run_id']].update(operation=op,epoch=epoch+1,target=target,connected=True)
                return self.status(record)
            def _command(self,record,action,**kw):
                assert action=='cable'
                relays[record['run_id']].update(cable=kw['up'],cable_epoch=kw['cable_epoch']+1)
                return dict(route=self.status(record))
            def check(self,record):return False
        host.switch_manager=lambda:Switch()
        old=host.start
        def start(n,data,expected,prepare_nic=False):
            self.assertEqual(prepare_nic,2)
            return old(n,data,expected)
        host.start=start
        with tempfile.TemporaryDirectory() as tmp,patch('vm_stands.vm_lock',return_value=nullcontext()), \
                patch('vm_stand_runtime.vm_lock',return_value=nullcontext()),patch('vm_stand_hot.RelayControl',Relay):
            root=Path(tmp).resolve()
            row=Store(root).save(row,0)
            rt=Runtime(root,host)
            self.addCleanup(rt.close)
            def run(action):
                op=rt.make_plan(row['id'],action=action)['id']
                rt.execute(op,op)
                rt.jobs[op]['thread'].join(5)
                self.assertEqual(rt.status(op)['state'],'completed',rt.status(op))
            run('start')
            self.assertEqual(len(relays),4)
            args=dict(id=row['id'],revision=row['revision'],endpoint=dict(vm='a',nic='aux'))
            before=rt.hot_network(args)
            rt.close()
            rt=Runtime(root,host)
            self.addCleanup(rt.close)
            self.assertEqual(rt.hot_network(args),before)
            result=rt.hot_network(dict(args,up=False,save=True,**{k:before[k] for k in ('epoch','run','operation','cable_epoch')}))
            self.assertFalse(result['cable'])
            self.assertEqual(len(relays),4)
            self.assertTrue(rt.hot_network(dict(args,endpoint=dict(vm='a',nic='lan')))['cable'])
            view=rt.overview(row['id'])
            self.assertEqual(len(view['nic_slots']),4)
            run('stop')
            self.assertFalse(states)
            self.assertFalse(rt._journal(row['id']).get('routes'))
            run('start')
            self.assertFalse(rt.hot_network(args)['cable'])
            self.assertEqual(len(relays),8)
            run('stop')


class IndependentGroup(unittest.TestCase):
    def test_middle_nonstart_does_not_hide_third(self):
        host=FakeHost()
        host.fail='b'
        row=upgrade(create('Group',['a','b','c']))
        with tempfile.TemporaryDirectory() as tmp,patch('vm_stands.vm_lock',return_value=nullcontext()), \
                patch('vm_stand_runtime.vm_lock',return_value=nullcontext()):
            root=Path(tmp).resolve()
            row=Store(root).save(row,0)
            rt=Runtime(root,host)
            self.addCleanup(rt.close)
            op=rt.make_plan(row['id'])['id']
            rt.execute(op,op)
            rt.jobs[op]['thread'].join(5)
            job=rt.status(op)
            self.assertEqual(job['state'],'failed')
            self.assertEqual(job['steps'],{'a':'qmp-ready','b':'failed','c':'qmp-ready'})
            self.assertEqual(job['error'].count('injected start failure'),1)
            self.assertEqual(set(host.active),{'a','c'})


class AdditionalGuards(unittest.TestCase):
    def test_slot_link_saved_write_retry_never_reissues_link(self):
        from vm_network_plan import slot_cable
        row,host=lab()
        owner=dict(pid=10,created=111)
        host.active['a']=owner
        req=dict(vm_id='a',slot='rp2',mac=MAC,network_id=A)
        active=dict(claim=B)
        journal=dict(owned=dict(a=dict(config_hash=host.config_hash('a'))),topology=fingerprint(row),
            nic_attached={'a/rp2':active},nic_operations={B:dict(state='attached',identity=owner,request=req)})
        rt=Mock()
        rt.host=host
        rt.store.read.return_value=row
        rt._journal.side_effect=[journal,PermissionError('locked'),journal,None]
        args=dict(id=row['id'],operation=B,confirm=MAC,vm_epoch=epoch(owner),up=False,save=True,run=V,cable_epoch=0)
        control=Mock()
        state=dict(cable=True,epoch=1,cable_epoch=0)
        changed=dict(state,cable=False,cable_epoch=1)
        control._command.return_value=dict(route=changed)
        with patch('vm_network_plan.slot_link',side_effect=[(control,dict(run_id=V),s) for s in (state,changed)]), \
                patch('vm_runtime.vm_lock',return_value=nullcontext()):
            self.assertEqual(slot_cable(rt,args)['save_error'],'locked')
            self.assertNotIn('save_error',slot_cable(rt,dict(args,save_only=True,cable_epoch=1)))
        self.assertEqual(control._command.call_count,1)
        self.assertFalse(journal['saved_slots']['a/rp2']['cable'])

    def test_no_agent_no_guest_write(self):
        import vm_guest_network
        service=Mock()
        service.name.return_value='a'
        host=service.stand_runtime.host
        host.config.return_value={}
        identity=dict(pid=1,created=2)
        host.identity.return_value=identity
        with patch('vm_runtime.vm_lock',return_value=nullcontext()),patch('vm_guest_network.vm_guard'), \
                patch('vm_guest_network.NetworkAgent') as agent:
            with self.assertRaisesRegex(ValueError,'Нет Guest Agent'):
                vm_guest_network.query(service,dict(vm_epoch=epoch(identity),mac=MAC,confirm=MAC,renew=True))
            service.query.assert_not_called()
            agent.assert_not_called()

    def test_claim_projection_and_spare_in_diagram(self):
        from vm_network_plan import project_routes
        row,host=lab()
        route=layout(row,host.data)['routes']['a/lan']
        route.update(choice=W,route=dict(operation=A))
        idx=route['targets'][W]['index']
        ports=[{} for _ in range(idx+1)]
        ports[idx]=dict(connected=True,claim=A,access_vlan=20,port=3333)
        temp=dict(vm='a',nic='extra',temporary=True,vm_state='running',connected=True)
        result=dict(members={'a':'running'},networks={B:dict(status=dict(ports=ports))},
            network_diagnostics=[dict(id=A,category='connection',members=[dict(vm='a',nic='lan'),temp]),
                                 dict(id=B,category='',members=[])])
        project_routes(result,dict(routes={'a/lan':route}))
        origin,dest=result['network_diagnostics']
        self.assertEqual(origin['members'],[temp])
        self.assertTrue(dest['members'][0]['connected'])
        self.assertEqual(dest['members'][0]['access_vlan'],20)

"""One snapshot for the whole window. No VM mutations or relay launches on refresh."""
import time
from vm_nic_hotplug import epoch
from vm_network_plan import address
from vm_stand_plan import upgrade
from vm_stand_runtime import fingerprint
from vm_stand_hot import HotSession
from vm_nic_add import view,request_for
from vm_nic_remove import preview
import uuid


def snapshot(service,states,args):
    runtime=service.stand_runtime
    machines={}
    for name,status in states.items():
        if status not in ('running','paused'):
            # Never retire a tab on a stale process inventory while its watcher is live.
            if status in ('stopped','error'):
                watcher=service.watchers.get(name)
                try:
                    if watcher is not None:states[name]='stopped' if watcher.poll() is not None else 'unavailable'
                except OSError:states[name]='unavailable'
            continue
        try:
            data=runtime.host.config(name)
            identity=runtime.host.identity(name,data)
            if not identity:raise ValueError('QMP')
            machines[name]=dict(id=name,state=status,epoch=epoch(identity),pid=identity['pid'],
                created=str(identity['created']),seconds=max(0,int(time.time()+11644473600-identity['created']/1e7)),
                label=data.get('label') or name,profile=data.get('launch_profile','whpx'),cards=[],slots=[])
        except (ValueError,OSError,KeyError):
            states[name]='unavailable'
    owners={}
    if machines:
        for item in runtime.store.list()['rows']:
            row=upgrade(item)
            try:journal=runtime._journal(row['id'])
            except (ValueError,OSError):continue
            for name in set(row['members']).intersection(machines):
                owner=journal.get('owned',{}).get(name,{})
                if not owner.get('identity') or epoch(owner['identity'])!=machines[name]['epoch']:continue
                owners[name]=(row,journal)
                machines[name].update(stand=row['name'],stand_id=row['id'],revision=row['revision'])
    # Read expensive pipe diagnostics only for the selected tab.
    name=args.get('active')
    if name in machines:
        item=machines[name]
        try:
            data=runtime.host.config(name)
            cards=item['cards']=[dict(id=n['id'],mac=n.get('mac') or '',model=n.get('model',''),
                label=n.get('type','user')+' · профиль',guest='не проверен')
                for n in service_network(data)]
            if name in owners:
                row,journal=owners[name]
                owner=journal['owned'][name]
                if (journal.get('topology')!=fingerprint(row) or owner['config_hash']!=runtime.host.config_hash(name)):
                    raise ValueError('Стенд или профиль изменился. Выполни сверку.')
                populate(runtime,row,journal,item)
            for card in cards:
                observation=getattr(service,'guest_addresses',{})
                value=observation.get((name,card['mac'].lower())) if isinstance(observation,dict) else None
                if value and value[0]==item['epoch']:
                    card['guest']='QGA '+time.strftime('%H:%M:%S',time.localtime(value[1]))+' · '+(', '.join(value[2]) or 'не назначен')
            item['loaded']=True
        except (KeyError,ValueError,OSError,TypeError) as error:
            item.update(problem=str(error),cards=[],slots=[])
    jobs={}
    for op in args.get('jobs',[])[:64]:
        try:
            status=runtime.status(op)
            jobs[op]={k:status.get(k) for k in ('state','error','steps')}
        except (ValueError,OSError):pass
    return dict(states=states,machines=machines,jobs=jobs)


def service_network(data):
    from vm_network import import_legacy
    return import_legacy(data)['adapters']


def populate(runtime,row,journal,item):
    from vm_network_plan import slot_key
    name=item['id']
    pending=journal.get('nic_pending')
    if pending:
        item['pending']=pending
    cache={}
    def observe(card,network,index,vlan):
        if network not in cache:
            cache[network]=runtime.host.switch_manager().status(journal['switches'][network])
        status=cache[network]
        port=status['ports'][index]
        card['connected']=port['connected']
        for scope in status.get('dhcp_leases',[]):
            if scope['vlan']!=(vlan or 0):continue
            for lease in scope.get('addresses',[]):
                if lease['mac'].lower()==card['mac'].lower().replace(':',''):card['lease']=lease['ip']
    for card in item['cards']:
        end=dict(vm=name,nic=card['id'])
        route=journal.get('routes',{}).get(address(end))
        if not route and journal.get('hot',{}).get('endpoint')==end:route=journal['hot']
        try:
            if route:
                card.update(prepared=True,endpoint=end,label='Маршрут неизвестен')
                if route.get('intent'):raise ValueError('Нужна сверка перехода')
                session=HotSession(runtime,row,journal,route)
                state=session.reconcile()
                detail=session.describe(state)
                card.update(detail)
                dest=session.targets.get(detail['choice'])
                if dest:observe(card,dest['network'],dest['index'],dest.get('vlan'))
            else:
                for group in row.get('switches',[]):
                    for i,member in enumerate(group['members']):
                        if (name,card['id'])!=(member['vm'],member['nic']):continue
                        vlan=next((v['vlan'] for v in group.get('segments',[]) if v['id'] in member['segments']),None)
                        card['label']=group['name']+(f' · Access {vlan}' if vlan and member['mode']=='access' else ' · Trunk' if vlan else '')
                        observe(card,group['id'],i,vlan)
        except (ValueError,OSError,KeyError) as error:
            card['problem']=str(error)
    slots=journal.get('nic_slots') or ([journal['nic_slot']] if journal.get('nic_slot') else [])
    for slot in slots:
        if slot['vm']!=name:continue
        info=view(row,journal,slot)
        if not info:continue
        removal=preview(row,journal,slot)
        token=uuid.uuid4().hex
        saved=journal.get('saved_slots',{}).get(slot_key(slot),{})
        plan=removal['plan'] if removal else info['plan']
        pending_record=journal.get('nic_operations',{}).get(pending,{})
        if info['adapters'] and not removal:
            binding=info['adapters'][0]
            if pending_record.get('state')=='device_absent' and pending_record['request']['device_id']==binding['device_id']:continue
            item['cards'].append(dict(id=binding['device_id'],model=binding['model'],mac=binding['mac'],
                                    slot=binding['slot'],label='Нужна сверка · '+slot['network_name']))
        if removal:
            card=dict(id=plan['device_id'],model=plan['model'],mac=plan['mac'],label=slot['network_name'],
                      slot=slot['slot'],saved=saved.get('mac','до выключения'))
            from vm_network_plan import slot_link
            from vm_nic_hotplug import active_key
            try:
                _,record,state=slot_link(runtime,journal,journal['nic_attached'][active_key(plan)])
                card.update(cable=state.get('cable'),cable_epoch=state.get('cable_epoch'),
                            saved_cable=saved.get('cable',True) if saved else None,
                            operation=state['operation'],run=record['run_id'])
            except (KeyError,ValueError,OSError):card['problem']='Канал карты не подтверждён.'
            observe(card,plan['network_id'],plan['port_id'],None)
            item['cards'].append(card)
        if not pending and (removal or info['state']=='available'):
            item['slots'].append(dict(plan=plan,operation_id=token,network=slot['network_name'],
                mac=plan['mac'] if removal else request_for(plan,token)['mac'],saved=saved.get('mac',''),
                warning=removal['warning'] if removal else 'Добавление VirtIO на '+slot['slot']))

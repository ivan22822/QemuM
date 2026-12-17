"""Per-run port allocation and stand-only next-boot preferences."""
from copy import deepcopy
from collections import Counter
import re
from vm_network import forwarding
from vm_nic_add import preparation, NicConflict


def address(endpoint):
    return endpoint['vm']+'/'+endpoint['nic']


def slot_key(slot):
    return slot['vm']+'/'+slot['slot']


def forwards(adapter):
    result=[]
    rules=adapter.get('hostfwd',[]) if adapter.get('type','user')=='user' else []
    for rule in rules:
        match=forwarding(rule)
        if match[2]=='127.0.0.1' and match[4] in ('','10.0.2.15') and not adapter.get('net'):
            result.append(f'{match[1]}:127.0.0.1:{int(match[3])}-:{int(match[5])}')
    return result,len(rules)-len(result)


def layout(row,configs):
    """Fixed Access ports avoid changing the VLAN of an occupied port mid-move."""
    from vm_live_nic import MODELS, LIMIT, compatible
    groups=row.get('switches',[])
    counts={g['id']:len(g['members']) for g in groups}
    policies={g['id']:[] for g in groups}
    routes={}
    slots=[]
    macs=Counter((n.get('mac') or '').lower() for d in configs.values()
                 for n in d.get('network_adapters') or [])
    for home in groups:
        for index,end in enumerate(home['members']):
            data=configs[end['vm']]
            adapter=next((n for n in data.get('network_adapters') or [] if n['id']==end['nic']),{})
            mac=(adapter.get('mac') or '').lower()
            if (adapter.get('model','virtio-net-pci') not in MODELS
                    or not mac or macs[mac]!=1 or end.get('mode')=='trunk'):
                continue
            targets={}
            home_id=end['segments'][0] if 'segments' in end else home['id']
            for group in groups:
                network=group['id']
                for area in group.get('segments',[group]):
                    key=area['id']
                    vlan=area.get('vlan')
                    label=group['name']+(f" · Access {vlan} · "+area['name'] if vlan else '')
                    if key==home_id and group==home:
                        port=index
                    else:
                        port=counts[network]
                        if port>=64:continue
                        counts[network]+=1
                        if vlan:policies[network].append('a'+str(vlan))
                    targets[key]=dict(network=network,index=port,name=label,vlan=vlan)
            rules,dropped=forwards(adapter)
            routes[address(end)]=dict(endpoint=dict(vm=end['vm'],nic=end['nic']),mac=mac,
                targets=targets,model=adapter.get('model','virtio-net-pci'),home=home_id,rules=rules,dropped=dropped)
    for name in row['order']:
        number=0
        if any(n.get('id') in ('rp1','rp2') or 'id=rp' in (n.get('device_options') or '')
               for n in configs[name].get('network_adapters') or []):continue
        ordered=sorted(groups,key=lambda g:any(e['vm']==name for e in g['members']))
        for group in ordered*2:
            key=group['id']
            if counts[key]>=64:continue
            try:slot=preparation(dict(vm=name,network_id=key),row,configs,dedicated=True)
            except NicConflict:continue
            number+=1
            slot.update(slot='rp'+str(number),port_id=counts[key])
            slots.append(slot)
            counts[key]+=1
            if number==2:break
    # Reserve switch ports only. Extra relays start on the first attachment.
    spares={}
    for name in row['order']:
        if not compatible(configs[name]):continue
        for i in range(len(configs[name].get('network_adapters',[]))+1,LIMIT+1):
            targets={}
            for group in groups:
                network=group['id']
                for area in group.get('segments',[group]):
                    if counts[network]>=64:break
                    vlan=area.get('vlan')
                    label=group['name']+(f' · Access {vlan}' if vlan else '')
                    targets[area['id']]=dict(id=area['id'],network=network,index=counts[network],name=label,vlan=vlan)
                    counts[network]+=1
                    if vlan:policies[network].append('a'+str(vlan))
            if targets:spares[name+'/'+str(i)]=targets
    return dict(counts=counts,policies=policies,routes=routes,slots=slots,spares=spares)


def preferences(journal,route):
    entry=journal.get('saved_routes',{}).get(address(route['endpoint']),{})
    if entry.get('mac')!=route['mac']:return {}
    return entry


def initial(journal,route):
    saved=preferences(journal,route)
    key=saved.get('choice',route['home'])
    if key not in route['targets'] and key not in ('nat','external'):
        raise ValueError('Сохранённая сеть недоступна. Проверь определение стенда.')
    if key=='external' and saved.get('rules')!=route['rules']:
        raise ValueError('Изменились пробросы внешнего NAT. Проверь настройки профиля.')
    return key,saved.get('cable',True)


def start_routes(runtime,row,journal,value,name):
    from vm_stand_hot import HotSession
    for key,route in value.get('layout',{}).get('routes',{}).items():
        if route['endpoint']['vm']!=name:continue
        lease=value['leases'].pop('relay/'+key)
        port=lease.getsockname()[1]
        lease.close()
        item=journal.setdefault('routes',{})[key]=deepcopy(route)
        HotSession(runtime,row,journal,item).start(port)


def restore_slots(runtime,row,journal,name):
    # The outer job already owns the stand and VM mutexes, and persists each checkpoint.
    from vm_nic_add import Addition,selection
    import uuid
    for slot in journal.get('nic_slots',[]):
        if slot['vm']!=name:continue
        saved=journal.get('saved_slots',{}).get(slot_key(slot))
        if not saved:continue
        if saved['network_id']!=slot['network_id'] or not re.fullmatch('52:54:00(:[0-9a-f]{2}){3}',saved['mac']):
            raise ValueError('Изменилось назначение сохранённого слота.')
        token=saved['mac'].replace(':','')[6:]+uuid.uuid4().hex[6:]
        worker=Addition(runtime,dict(plan=selection(row,journal,slot),operation_id=token))
        worker.initial_cable=saved.get('cable',True)
        result=runtime._nic_operation(worker.request,prepare=worker.prepare,drive=worker.drive,boot=journal)
        if result['state']!='attached':
            raise ValueError('Сохранённая карта не подтверждена. Выполни сверку.')


def save_slot(runtime,args):
    from vm_runtime import vm_lock
    from vm_stands import identifier
    from vm_nic_hotplug import guard,epoch,active_key
    from vm_stand_runtime import fingerprint
    key=identifier(args['id'])
    with vm_lock(runtime.root,'stand-execution-'+key):
        journal=runtime._journal(key)
        guard(journal)
        row=runtime.store.read(key)
        record=journal['nic_operations'][identifier(args['operation_id'])]
        req=record['request']
        name=req['vm_id']
        with runtime.host.lock(name):
            owner=runtime.host.identity(name,runtime.host.config(name))
            if (not owner or record['identity']!=owner or epoch(owner)!=args['vm_epoch']
                    or journal['topology']!=fingerprint(row) or req['mac']!=args['confirm']
                    or journal['owned'][name]['config_hash']!=runtime.host.config_hash(name)):
                raise ValueError('Карта или запуск изменились.')
            active=journal.get('nic_attached',{}).get(active_key(req))
            saved=journal.setdefault('saved_slots',{})
            slot=name+'/'+req['slot']
            if record['state']=='attached' and active and active['claim']==args['operation_id']:
                saved[slot]=dict(network_id=req['network_id'],mac=req['mac'])
            elif record['state']=='detached' and not active and saved.get(slot,{}).get('mac') in (None,req['mac']):
                saved.pop(slot,None)
            else:raise ValueError('Карта изменилась. Сначала выполни сверку.')
            runtime._journal(key,journal)
            return dict(saved=True)


def project_routes(result,journal,live=None):
    """Project committed claims into the existing stand diagram without editing the draft."""
    by_id={d['id']:d for d in result['network_diagnostics']}
    for diag in by_id.values():
        diag['projected']=True
        diag['members']=[m for m in diag['members'] if address(m) not in journal['routes']]
    for route in journal['routes'].values():
        card=(live or {}).get(address(route['endpoint']),{})
        if card.get('present') is False:continue
        key=route.get('choice')
        target=route['targets'].get(key)
        if not target:continue  # NAT is not a switch port.
        network=target['network']
        if network not in by_id:continue
        status=result['networks'].get(network,{}).get('status',{})
        ports=status.get('ports',[])
        port=ports[target['index']] if len(ports)>target['index'] else {}
        ok=(not route.get('intent') and port.get('connected') and port.get('claim') and
            port['claim']==route.get('route',{}).get('operation') and
            port.get('access_vlan')==target.get('vlan'))
        end=route['endpoint']
        by_id[network]['members'].append(dict(end,model=card.get('model',route.get('model','virtio-net-pci')),mac=route['mac'],
            vm_state=result['members'].get(end['vm'],'unknown'),problem='' if ok else 'connection',
            connected=bool(ok),port=port.get('port',0),access_vlan=target.get('vlan'),nat=[],
            mode='access' if target.get('vlan') else '',segments=[key] if target.get('vlan') else []))
    for diag in by_id.values():
        if diag['category'] in ('','connection'):
            diag['category']='connection' if any(m['vm_state']=='running' and not m['connected']
                                                 for m in diag['members']) else ''


def slot_link(runtime,journal,active):
    """The removable NIC owns one fixed upstream until its confirmed removal."""
    from vm_hot_network import RelayControl
    req=active['binding']
    record=journal['nic_operations'][active['claim']]['relay']
    switch=journal['switches'][req['network_id']]
    manager=runtime.host.switch_manager()
    control=RelayControl(runtime.root,manager.helper)
    status=control.status(record)
    port=manager.status(switch)['ports'][req['port_id']]
    if (switch['run_id']!=req['run_id'] or port.get('claim')!=active['claim']
            or not port['connected'] or status['operation']!=active['claim']
            or not status.get('guest_connected') or not status.get('connected')
            or status['target']['port']!=port['port'] or status['target']['network']!=req['network_id']):
        raise ValueError('Не подтверждён канал добавленной карты.')
    return control,record,status


def slot_cable(runtime,args):
    from vm_runtime import vm_lock
    from vm_stands import identifier
    from vm_nic_hotplug import guard,epoch,active_key
    from vm_stand_runtime import fingerprint
    key=identifier(args['id'])
    with vm_lock(runtime.root,'stand-execution-'+key):
        journal=runtime._journal(key)
        guard(journal)
        row=runtime.store.read(key)
        op=identifier(args['operation'])
        item=journal['nic_operations'][op]
        req=item['request']
        name=req['vm_id']
        active=journal['nic_attached'].get(active_key(req))
        with runtime.host.lock(name):
            owner=runtime.host.identity(name,runtime.host.config(name))
            if (not active or op!=active['claim'] or not owner or item['identity']!=owner
                    or epoch(owner)!=args['vm_epoch'] or journal['topology']!=fingerprint(row)
                    or req['mac']!=args['confirm'] or journal['owned'][name]['config_hash']!=runtime.host.config_hash(name)):
                raise ValueError('Карта или запуск изменились.')
            control,record,state=slot_link(runtime,journal,active)
            if (state.get('cable_epoch')!=args['cable_epoch'] or record['run_id']!=args['run']
                    or type(args['up']) is not bool):raise ValueError('Сверь кабель карты.')
            if not args.get('save_only'):
                state=control._command(record,'cable',epoch=state['epoch'],
                    cable_epoch=state['cable_epoch'],up=args['up'])['route']
            if state['cable']!=args['up']:raise ValueError('Состояние кабеля не подтверждено.')
            result=dict(connected=True,label='Кабель '+('подключён' if state['cable'] else 'отключён'),
                        cable_epoch=state['cable_epoch'])
            if args.get('save') is True:
                journal.setdefault('saved_slots',{})[name+'/'+req['slot']]=dict(network_id=req['network_id'],
                    mac=req['mac'],cable=state['cable'])
                try:runtime._journal(key,journal)
                except (ValueError,OSError) as exc:result['save_error']=str(exc)
            return result

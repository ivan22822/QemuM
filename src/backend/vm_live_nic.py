"""Managed NIC frontends. A disconnected device keeps its backend for reattachment."""
from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import re
import tempfile
import uuid

from vm_network import adapter_specs, import_legacy, validate
from vm_nic_hotplug import epoch, vm_guard, guard
from vm_stands import Store, identifier

MODELS = ('virtio-net-pci','e1000e','e1000','rtl8139')
PCI = ('e1000','rtl8139')
LIMIT = 8


def require(ok, message):
    if not ok:
        raise ValueError(message)


def digest(value):
    return hashlib.sha256(json.dumps(value,sort_keys=True).encode()).hexdigest()


def read(root,name):
    path=Path(root)/'nic-runtime'/(digest(name.casefold())+'.json')
    Store(root).safe(path)
    if not path.exists():
        return path, {}
    require(path.stat().st_nlink==1 and path.stat().st_size<=1024*1024,'Проверь журнал карт.')
    state=json.loads(path.read_text(encoding='utf-8'))
    require(isinstance(state,dict),'Журнал карт повреждён.')
    return path,state


def write(path,state):
    path.parent.mkdir(exist_ok=True)
    Store(path.parent.parent).safe(path)
    temp=None
    try:
        with tempfile.NamedTemporaryFile(dir=path.parent,delete=False,mode='w',encoding='utf-8') as f:
            temp=Path(f.name)
            json.dump(state,f,ensure_ascii=False)
            f.flush()
            os.fsync(f.fileno())
        os.replace(temp,path)
    finally:
        if temp is not None:
            temp.unlink(missing_ok=True)


def signature(data):
    media=data.get('disk_path') or data.get('iso_path')
    return digest([media,data.get('network_adapters'),data.get('extra_args'),data.get('disk_bus'),data.get('vbox_controller')])


def compatible(data):
    flags={s.split('=',1)[0] for s in data.get('extra_args',[])}
    return not flags.intersection(('-device','-net','-netdev','-nic','-readconfig','-machine','-M','-incoming','-loadvm','-pci'))


def bus(index,model,pc):
    if pc or model in PCI:
        return dict(bus='qmlegacy',addr=hex(index-1))
    return dict(bus='qmport'+str(index),addr='0x0')


def topology(count,pc):
    if pc:
        return ['-device','pci-bridge,id=qmlegacy,chassis_nr=48']
    result=[]
    for i in range(1,count+2):
        spec=f'pcie-root-port,id=qmport{i},slot={i+8},chassis={i+8}'
        if count>12:
            spec+=f',addr={hex(24+(i-1)//8)}.{(i-1)%8},multifunction=on'
        result+=['-device',spec]
    return result+['-device',f'pcie-pci-bridge,id=qmlegacy,bus=qmport{count+1}']


def default_mac(name,index):
    raw=digest([name,index])
    return '52:54:00:'+':'.join(raw[i:i+2] for i in (0,2,4))


def cold(root,name,profile,data,scope='',streams=None):
    """Build a private command line, never rewrite the VM file or import manual devices."""
    if not compatible(profile):
        return None,None
    adapters=import_legacy(data)['adapters']
    if '-nodefaults' in data.get('extra_args',[]) and 'network_adapters' not in data and not data.get('disk_path'):
        adapters=[]
    if any(n['id'].lower().startswith(('qmnic','qmport','qmlegacy','qmextra','qmnat')) for n in adapters):
        return None,None
    pc=(data.get('vbox_controller') or [data.get('disk_bus')])[0]=='ide'
    count=max(LIMIT,len(adapters))
    path,state=read(root,name)
    saved=state.get('profiles',{}).get(scope,{})
    if saved.get('signature')!=signature(profile):
        saved={}
    prefs=saved.get('cards',{})
    cards={}
    args=['-nic','none']+topology(count,pc)
    validate(data)
    for i in range(1,count+1):
        key=str(i)
        pref=prefs.get(key,{})
        original=i<=len(adapters)
        if original:
            nic=adapters[i-1]
            backend,device=adapter_specs(nic)
            if nic.get('device_options') or nic.get('model','virtio-net-pci') not in MODELS:
                args+=['-netdev',backend,'-device',device]
                continue
        else:
            if not pref.get('present'):
                continue
            nic=dict(id='qmextra'+key,type='user',restrict=True)
        mac=(nic.get('mac') or pref.get('mac') or default_mac(name,i)).lower()
        model=pref.get('model',nic.get('model','virtio-net-pci'))
        require(model in MODELS and (nic.get('mac') or re.fullmatch(r'52:54:00(:[a-f0-9]{2}){3}',mac)),
                'Повреждён сохранённый адаптер.')
        if pref.get('home'):
            require((streams or {}).get(key),'Сохранённая сеть недоступна. Сверь стенд перед запуском.')
        if (streams or {}).get(key):
            nic=dict(id=nic['id'],type='socket',mode='connect',address='127.0.0.1',port=streams[key])
        target=pref.get('target','profile' if original else 'nat')
        require(target in ('profile','nat','external'),'Неизвестный режим сети.')
        if nic.get('type','user')!='user':
            target='profile'
        card=dict(index=i,id=nic['id'],model=model,mac=mac,original=original,
                  present=pref.get('present',True),target=target,user=nic.get('type','user')=='user',
                  cable=True,backends=[],home=pref.get('home'))
        if original or not card['user']:
            args+=['-netdev',adapter_specs(nic)[0]]
            card['backends'].append('profile')
        if target!='profile':
            args+=['-netdev',adapter_specs(dict(id=netid(card),type='user',restrict=target=='nat'))[0]]
            card['backends'].append(target)
        if card['present']:
            front=properties(card,pc)
            args+=['-device',front.pop('driver')+','+','.join(k+'='+v for k,v in front.items())]
        cards[key]=card
    require(len({c['mac'] for c in cards.values()})==len(cards),'Совпадают MAC управляемых карт.')
    state['run']=dict(scope=scope,signature=signature(profile),pc=pc,cards=cards,
                      count=count,base=len(adapters),revision=uuid.uuid4().hex)
    return args,(path,state)


def register(plan,process):
    if not plan:
        return
    from vm_runtime import ProcessWatcher
    path,state=plan
    watcher=ProcessWatcher(process.pid)
    try:
        state['run']['epoch']=epoch(dict(pid=process.pid,created=watcher.creation_time))
        write(path,state)
    finally:
        watcher.close()


def netid(card):
    return card['id'] if card['target']=='profile' else 'qmnat'+str(card['index'])+card['target']


def properties(card,pc):
    i=card['index']
    return dict(driver=card['model'],id='qmnic'+str(i),mac=card['mac'],netdev=netid(card),**bus(i,card['model'],pc))


def preference(card):
    return {k:card[k] for k in ('mac','model','target','present')}


def project(root,journal,scope):
    live={}
    for name,owner in journal.get('owned',{}).items():
        try:
            run=read(root,name)[1].get('run',{})
            if run.get('scope')==scope and run.get('epoch')==epoch(owner['identity']):
                live.update({name+'/'+card['id']:card for card in run['cards'].values()})
        except (ValueError,OSError,KeyError,TypeError):
            continue
    return live


def describe(root,item,data,journal=None):
    if not isinstance(root,(str,Path)):
        return
    _,state=read(root,item['id'])
    run=state.get('run',{})
    scope=item.get('stand_id','')
    if run.get('epoch')!=item['epoch'] or run.get('scope')!=scope or run.get('signature')!=signature(data):
        return
    saved=state.get('profiles',{}).get(scope,{})
    prefs=saved.get('cards',{}) if saved.get('signature')==run['signature'] else {}
    item['nic_revision']=run['revision']
    item['nic_pending']=run.get('pending',{}).get('index',0)
    item['nic_models']=list(MODELS)
    cards=item['cards']
    for key,c in run['cards'].items():
        card=next((x for x in cards if x['id']==c['id']),None)
        if not card:
            card=dict(id=c['id'],label='Дополнительная карта')
            cards.append(card)
        base_model=card.get('model','virtio-net-pci')
        card.update(managed=c['index'],mac=c['mac'],model=c['model'],present=c['present'],
                    user=c['user'],original=c['original'],target=c['target'])
        if c['user']:
            card['cable']=c['cable']
            if c['target']!='profile':
                card['label']='NAT · '+('изолированный' if c['target']=='nat' else 'выход наружу')
        if not c['present']:
            card.update(label='Снята · '+card['label'],connected=False,cable=False)
            card.pop('lease',None)
        card['can_save']=preference(c)!={k:prefs.get(key,{}).get(k) for k in preference(c)} if key in prefs else (
            not c['original'] or c['target']!='profile' or not c['present'] or
            base_model!=c['model'])
        if key in prefs:
            card['next_model']=prefs[key]['model'] if prefs[key]['present'] else 'отключена'
    free=next((i for i in range(run['base']+1,run['count']+1)
               if str(i) not in run['cards']),None)
    if free:
        item['nic_free']=free
        item['nic_targets']=list((journal or {}).get('layout',{}).get('spares',{}).get(item['id']+'/'+str(free),{}).values())


def check_front(query,c,pc):
    props=properties(c,pc)
    objects=query('qom-list',dict(path='/machine/peripheral'))
    obj=next((d for d in objects if d['name']==props['id']),None)
    if not obj:
        return False
    require(obj['type']=='child<'+c['model']+'>','Модель устройства изменилась.')
    for field in ('netdev','mac'):
        value=query('qom-get',dict(path='/machine/peripheral/'+props['id'],property=field))
        require(value==props[field],'MAC или подключение карты изменились.')
    return True

def prepare_stream(runtime,row,journal,name,card,targets,choice):
    from vm_stand_hot import HotSession
    from vm_stand_runtime import reserve
    key=name+'/'+card['id']
    require(choice in targets or choice in ('nat','external'),'Сеть недоступна.')
    route=dict(endpoint=dict(vm=name,nic=card['id']),model=card['model'],mac=card['mac'],
               home=choice,targets=targets,rules=[],dropped=0,extra=True)
    require(key not in journal.get('routes',{}),'Канал этой карты уже подготовлен.')
    journal.setdefault('routes',{})[key]=route
    session=HotSession(runtime,row,journal,route)
    with reserve() as lease:
        port=lease.getsockname()[1]
    session.start(port)
    return session,port


def boot_streams(runtime,row,journal,name):
    spares=journal.get('layout',{}).get('spares',{})
    if not spares:
        return {}
    profile=runtime.host.config(name)
    _,state=read(runtime.root,name)
    prefs=state.get('profiles',{}).get(row['id'],{})
    if prefs.get('signature')!=signature(profile):
        return {}
    ports={}
    for key,c in prefs.get('cards',{}).items():
        if not c.get('present') or not c.get('home'):
            continue
        targets=spares.get(name+'/'+key)
        require(targets,'Нет места для сохранённого маршрута. Проверь порты стенда.')
        _,ports[key]=prepare_stream(runtime,row,journal,name,dict(c,id='qmextra'+key),targets,c['home'])
    return ports


def check_route(root,name,scope,owner,nic,revision):
    # Caller holds the stand and VM locks. Legacy routes have no managed run.
    run=read(root,name)[1].get('run',{})
    current=run.get('scope')==scope and run.get('epoch')==epoch(owner)
    if revision:
        require(current and revision==run.get('revision'),'Карта изменилась. Обнови дашборд.')
    if current:
        require(not run.get('pending'),'Сначала сверь незавершённую операцию карты.')
        card=next((c for c in run['cards'].values() if c['id']==nic),None)
        require(not card or card['present'],'Карта снята. Сначала верни её.')


def operate(service,args):
    import vm
    from contextlib import ExitStack
    from vm_runtime import vm_lock
    from vm_stand_plan import upgrade
    from vm_stand_runtime import fingerprint
    name=service.name(args)
    runtime=service.stand_runtime
    scope=args.get('stand_id','')
    with ExitStack() as locks:
        if scope:
            locks.enter_context(vm_lock(runtime.root,'stand-execution-'+identifier(scope)))
        locks.enter_context(vm_lock(vm.ROOT,name))
        vm_guard(vm.ROOT,name)
        data=vm.load(name)
        owner=runtime.host.identity(name,data)
        path,state=read(runtime.root,name)
        run=state.get('run',{})
        require(owner and epoch(owner)==args.get('vm_epoch')==run.get('epoch')
                and scope==run.get('scope') and signature(data)==run.get('signature')
                and run.get('revision')==args.get('revision'),'Запуск или карта изменились. Обнови дашборд.')
        row=journal=None
        if scope:
            row=upgrade(runtime.store.read(scope))
            journal=runtime._journal(scope)
            guard(journal)
            require(journal.get('owned',{}).get(name,{}).get('identity')==owner
                    and journal.get('topology')==fingerprint(row)
                    and not journal.get('pending') and not journal.get('vlan_move')
                    and (journal.get('current') or {}).get('state') not in ('running','queued'),
                    'Сначала сверь состояние стенда.')
            if args.get('action')!='reconcile':
                require(not any(r.get('intent') and r['endpoint']['vm']==name
                                for r in journal.get('routes',{}).values()),
                        'Сначала сверь переключение сети.')
        def query(cmd,params=None):
            return vm.qmp_command(name,vm.checked_qmp_port(name,data),cmd,params,
                                  timeout=12 if cmd=='device_del' else 3,
                                  unplug_event=cmd=='device_del',owner=owner)
        require(query('query-status').get('running'),'Продолжи работу гостя перед изменением карт.')
        card=run['cards'].get(str(args.get('index')))
        if card and args.get('action') in ('remove','replace','restore','nat','cable','reconcile'):
            service.guest_addresses.pop((name,card['mac'].lower()),None)
        result=change(path,state,args,query,runtime,row,journal,name,owner)
        service.event(name,result['message'])
        return result


def change(path,state,args,query,runtime,row,journal,name,owner):
    run=state['run']
    cards=run['cards']
    i=args.get('index')
    require(type(i) is int and 1<=i<=run['count'],'Недопустимый слот.')
    key=str(i)
    action=args.get('action')
    pc=run['pc']
    old=cards.get(key)
    save=args.get('save') is True

    def commit(card,message,persist=save):
        cards[key]=card
        run.pop('pending',None)
        run['revision']=uuid.uuid4().hex
        if persist:
            profiles=deepcopy(state.get('profiles',{}))
            if profiles.get(run['scope'],{}).get('signature')!=run['signature']:
                profiles[run['scope']]=dict(signature=run['signature'],cards={})
            prefs=profiles[run['scope']]['cards']
            if card['present'] or card['original']:
                prefs[key]=preference(card)
                if card.get('home'):
                    prefs[key]['home']=card['home']
            else:
                prefs.pop(key,None)
            try:
                write(path,dict(state,profiles=profiles))
            except OSError as exc:
                if action=='save':
                    raise ValueError('Не удалось записать настройки. Повтори сохранение этой карты.') from exc
                # Preserve the observed hotplug result without changing next boot.
                # If this also fails, the on-disk intent still requires reconciliation.
                write(path,state)
                return dict(mac=card['mac'],save_error=str(exc),message=message+
                            ' Настройки следующего запуска не записаны. Повтори только сохранение этой карты.')
            state['profiles']=profiles
        else:
            write(path,state)
        return dict(message=message+(' Сохранено для следующего запуска.' if persist else ''),mac=card['mac'])

    pending=run.get('pending')
    if pending:
        require(action=='reconcile' and pending['index']==i,'Сначала сверь незавершённую операцию.')
        proposed=pending['card']
        if pending['phase']=='backend':
            # No device_del/device_add was submitted. Do not retry an uncertain netdev_add.
            network=query('human-monitor-command',{'command-line':'info network'})
            require(isinstance(network,str),'Нет ответа о состоянии сети.')
            exists=re.search(r'(?m)^\s*'+re.escape(netid(proposed))+r': index=\d+,type=',network)
            if exists:
                proposed['backends'].append(proposed['target'])
            if old:
                require(check_front(query,old,pc)==old['present'],'Сверь исходное устройство.')
                return commit(dict(old,backends=proposed['backends']),'Исходная карта сохранена.',False)
            if not proposed['user']:
                from vm_stand_hot import HotSession
                route=journal.get('routes',{}).get(name+'/'+proposed['id'])
                if route:
                    require(exists and HotSession(runtime,row,journal,route).reconcile().get('connected'),
                            'Канал стенда не подтверждён. Выключи стенд перед повтором.')
            if exists:
                return commit(dict(proposed,present=False),'Канал готов. Верни карту.',False)
            run.pop('pending')
            run['revision']=uuid.uuid4().hex
            write(path,state)
            return dict(message='Канал не создан. Можно повторить добавление.')
        if pending['phase']=='remove':
            require(not check_front(query,old,pc),'Устройство ещё присутствует. Дождись ответа гостя или выключи ВМ.')
            return commit(dict(old,present=False),'Подтверждено снятие. Можно вернуть карту.',False)
        if check_front(query,proposed,pc):
            return commit(proposed,'Подтверждено подключение.',False)
        return commit(dict(proposed,present=False),'Карта отсутствует. Проверь подключение.',False)

    require(action in ('add','restore','replace','remove','cable','nat','save'),'Неизвестная операция карты.')
    if action=='add':
        require(i>run['base'] and not (old or {}).get('present'),'Слот уже занят.')
        require(not old,'Для снятой карты выбери возврат с прежним MAC.')
        mac='52:54:00:'+os.urandom(3).hex(':')
        targets=(journal or {}).get('layout',{}).get('spares',{}).get(name+'/'+key,{})
        choice=args.get('target','nat')
        require(choice in ('nat','external') or choice in targets,'Сеть недоступна.')
        require(choice!='external' or args.get('allow_external') is True,'Подтверди выход наружу.')
        c=dict(index=i,id='qmextra'+key,model=args.get('model'),mac=mac,original=False,
               present=False,user=not targets,backends=[],target='profile' if targets else choice,cable=True)
        if targets:
            c['home']=choice
    else:
        require(old and args.get('mac')==old['mac'],'Сверь MAC адаптера.')
        c=dict(old,backends=list(old['backends']))
        require(check_front(query,c,pc)==c['present'],'Состояние устройства изменилось.')
        if action=='save':
            require(save,'Подтверди сохранение.')
            return commit(c,'Настройка карты подтверждена.',True)
        require(c['present']==(action!='restore'),'Адаптер уже изменился.')
        if action=='cable':
            require(c['user'] and not save,'Используй управление сетью стенда.')
            require(not c['cable'] or args.get('last') is True or
                    any(other['present'] and other.get('cable') for n,other in cards.items() if n!=key),
                    'Подтверди отключение последнего канала.')
            query('set_link',dict(name=properties(c,pc)['id'],up=not c['cable']))
            return commit(dict(c,cable=not c['cable']),'Состояние кабеля изменено.')
        if action=='nat':
            target=args.get('target')
            require(c['user'] and target in ('nat','external','profile') and target!=c['target']
                    and (target!='profile' or c['original']),'Выбери другую сеть.')
            require(target=='nat' or args.get('allow_external') is True,'Подтверди выход наружу.')
            c['target']=target
        if action in ('replace','restore'):
            c['model']=args.get('model',c['model'])
    require(c['model'] in MODELS,'Выбери поддерживаемую модель.')
    if action=='replace':
        require(c['model']!=old['model'],'Эта модель уже установлена.')
    if action in ('replace','remove','nat'):
        require(args.get('confirm')==c['mac'],'Подтверди отключение по MAC.')
        objects=query('qom-list',dict(path='/machine/peripheral'))
        active=sum(x['type'] in {'child<'+m+'>' for m in MODELS} for x in objects)
        require(active>1 or args.get('last') is True,'Это последняя карта. Подтверди потерю связи.')

    def checkpoint(phase):
        run['pending']=dict(index=i,card=c,phase=phase)
        run['revision']=uuid.uuid4().hex
        write(path,state)

    if action!='remove':
        require(any(t['name']==c['model'] for t in query('qom-list-types',{'implements':'device'})),
                'QEMU не предоставляет выбранную модель.')
        if c['target'] not in c['backends']:
            checkpoint('backend')
            if c['user']:
                query('netdev_add',dict(type='user',id=netid(c),restrict=c['target']=='nat'))
            else:
                require(action=='add','Сверь сеть стенда или перезапусти ВМ.')
                session,port=prepare_stream(runtime,row,journal,name,c,targets,choice)
                query('netdev_add',dict(type='stream',id=c['id'],server=False,
                      addr=dict(type='inet',host='127.0.0.1',port=str(port))))
                session.attach(owner)
            c['backends'].append(c['target'])
            if old:
                old=dict(old,backends=c['backends'])
                cards[key]=old
    if old and old['present']:
        checkpoint('remove')
        try:
            event=query('device_del',dict(id=properties(old,pc)['id']))
        except ValueError as exc:
            if str(exc).startswith('QMP device_del failed:'):
                commit(old,'Отказ.',False)
            raise
        if event=='DEVICE_UNPLUG_GUEST_ERROR':
            return commit(old,'Гость отказал, карта сохранена.',False)
        require(event=='DEVICE_DELETED' and not check_front(query,old,pc),'Снятие не подтверждено.')
        if action=='remove':
            return commit(dict(old,present=False),'Карта снята. Канал зарезервирован для возврата.')
    c.update(present=True,cable=True)
    checkpoint('add')
    try:
        query('device_add',properties(c,pc))
    except ValueError as exc:
        if not str(exc).startswith('QMP device_add failed:'):
            raise
        if old and old['present']:
            rollback=dict(old,backends=c['backends'],cable=True)
            run['pending']['card']=rollback
            write(path,state)
            query('device_add',properties(rollback,pc))
            require(check_front(query,rollback,pc),'Проверь возврат карты.')
            return commit(rollback,'Замена отклонена. Возвращена прежняя карта. '+str(exc),False)
        return commit(dict(c,present=False),'Подключение отклонено. '+str(exc),False)
    require(check_front(query,c,pc),'Подключение не подтверждено. Выполни сверку.')
    return commit(c,'Подключено · '+c['model']+' · '+c['mac']+'. Проверь драйвер и IP в госте.')

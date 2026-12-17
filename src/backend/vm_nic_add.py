"""One temporary stand NIC on a dedicated port. No changes to saved VM profiles."""
import re
import time
import uuid
from vm_hot_network import RelayControl
from vm_nic_hotplug import NicConflict, epoch, inspect_card, active_key
from vm_stands import identifier


def require(condition, reason):
    if not condition:
        raise NicConflict(reason)


def preparation(choice,row,configs,*,dedicated=False):
    require(type(choice) is dict and set(choice)=={'vm','network_id'},'Выбери ВМ и обычный коммутатор.')
    name=choice['vm']
    key=identifier(choice['network_id'])
    group=next((g for g in row.get('switches',[]) if g['id']==key),None)
    require(isinstance(name,str) and name in configs and group and 'segments' not in group
            and len(group['members'])<64 and (dedicated or all(e['vm']!=name for e in group['members'])),
            'Нужен отдельный коммутатор без VLAN со свободным портом.')
    data=configs[name]
    from vm_profiles import PROFILES
    from vm_live_nic import MODELS
    require(data.get('launch_profile','whpx') in PROFILES,'Неизвестный профиль запуска.')
    require((data.get('vbox_controller') or [data.get('disk_bus')])[0]!='ide','Для отдельного порта PCIe нужна машина q35.')
    require(any(n.get('model','virtio-net-pci') in MODELS and n.get('mac')
                for n in data.get('network_adapters') or []),'Нужна поддерживаемая карта с MAC.')
    extras=data.get('extra_args',[])
    allowed={'-display','-monitor','-serial','-kernel','-initrd','-append'}
    require(len(extras)%2==0 and all(flag in allowed for flag in extras[::2]),
            'Проверь Extra args. Автоматическая подготовка PCIe недоступна с ручной топологией.')
    return dict(vm=name,network_id=key,network_name=group['name'],port_id=len(group['members']),slot='rp1')


def find_slot(journal,req):
    return next((s for s in journal.get('nic_slots',[]) if s['vm']==req['vm_id'] and s['slot']==req['slot']),journal.get('nic_slot'))


def selection(row,journal,slot=None):
    slot=slot or journal.get('nic_slot')
    if not slot:
        return None
    owner=journal.get('owned',{}).get(slot['vm'])
    switch=journal.get('switches',{}).get(slot['network_id'])
    if not owner or not switch or switch.get('pending'):
        return None
    return dict(stand_id=row['id'],vm_id=slot['vm'],vm_epoch=epoch(owner['identity']),
                run_id=switch['run_id'],network_id=slot['network_id'],port_id=slot['port_id'],
                plan_revision=row['revision'],slot=slot.get('slot','rp1'),model='virtio-net-pci',mode='temporary',action='add')


def request_for(plan,operation):
    token=identifier(operation)
    return dict(plan,operation_id=token,device_id='nic'+token[:16],netdev_id='net'+token[:16],
                mac='52:54:00:'+':'.join(token[i:i+2] for i in (0,2,4)))


def view(row,journal,slot=None):
    plan=selection(row,journal,slot)
    if not plan:
        return None
    pending=journal.get('nic_pending')
    active=journal.get('nic_attached',{}).get(active_key(plan))
    return dict(plan=plan,operation_id=pending,state='unknown' if pending else 'attached' if active else 'available',
                adapters=[active['binding']] if active else [],guest='unknown',next_launch='unchanged')


def vacant(query,request):
    devices=query('qom-list',{'path':'/machine/peripheral'})
    require(any(x.get('name')==request['slot'] and x.get('type')=='child<pcie-root-port>' for x in devices),
            'Нет подготовленного PCIe-порта.')
    require(not any(x['name'] in (request['device_id'],request['netdev_id']) for x in devices),
            'ID устройства занят.')
    bridges=[d['pci_bridge'] for bus in query('query-pci') for d in bus['devices']
             if d.get('qdev_id')==request['slot'] and 'pci_bridge' in d]
    require(len(bridges)==1 and not bridges[0].get('devices'),'PCIe-порт занят.')
    network=query('human-monitor-command',{'command-line':'info network'})
    require(isinstance(network,str) and 'type=nic,' in network and request['mac'] not in network.lower()
            and request['device_id']+':' not in network,'Не удалось подтвердить свободный MAC или ID.')
    return network


def options(runtime,args):
    """Offer only actions supported by the saved stand and current launch."""
    key=identifier(args.get('id'))
    row=runtime.store.read(key)
    state=runtime.overview(key)
    require(row['revision']==state['revision']==args.get('revision'),'Стенд изменился. Открой его заново.')
    nic=state.get('nic_hotplug')
    if state.get('nic_slots') and not (nic or {}).get('operation_id'):
        if 'select' not in args:
            return dict(action='choose',choices=[dict(vm=c['plan']['vm_id'],slot=c['plan']['slot'],
                        network=c['network'],state=c['state']) for c in state['nic_slots']])
        choice=args['select']
        nic=next((c for c in state['nic_slots'] if c['plan']['vm_id']==choice.get('vm')
                  and c['plan']['slot']==choice.get('slot') and c['network']==choice.get('network')),None)
        require(nic,'Слот изменился.')
    if nic:
        plan=nic['plan']
        network=next(g for g in row['switches'] if g['id']==plan['network_id'])
        info=dict(vm=plan['vm_id'],network=network['name'],slot=plan['slot'],model=plan['model'])
        if nic.get('operation_id'):
            return dict(info,action='recover',operation_id=nic['operation_id'],phase=nic['phase'])
        if state['members'].get(plan['vm_id'])!='running':
            return dict(action='blocked',reason='Подготовленная ВМ остановлена или недоступна. Выполни сверку стенда.')
        if nic.get('remove'):
            removal=nic['remove']
            return dict(info,action='remove',plan=removal['plan'],warning=removal['warning'],
                        mac=removal['plan']['mac'],operation_id=uuid.uuid4().hex)
        if nic['state']=='available':
            op=uuid.uuid4().hex
            return dict(info,action='add',plan=plan,operation_id=op,mac=request_for(plan,op)['mac'])
        return dict(action='blocked',reason='Не удалось подтвердить владельца карты. Выполни сверку стенда.')
    if any(v!='stopped' for v in state['members'].values()):
        return dict(action='blocked',reason='Нет подготовленного слота. Выключи стенд и выбери «Временная карта» до запуска. Для смены сети существующей карты используй «Горячая сеть».')
    candidates=[]
    reasons=[]
    for name in row['members']:
        data=runtime.host.config(name)
        for group in row.get('switches',[]):
            choice=dict(vm=name,network_id=group['id'])
            try:
                slot=preparation(choice,row,{name:data})
            except NicConflict as exc:
                if str(exc) not in reasons:reasons.append(str(exc))
                continue
            candidates.append(dict(vm=name,network=slot['network_name'],choice=choice))
    if candidates:
        return dict(action='prepare',candidates=candidates)
    return dict(action='blocked',reason=' '.join(reasons) or 'Создай обычный коммутатор для дополнительной карты.')


class Addition:
    def __init__(self,runtime,args):
        require(type(args) is dict and set(args)=={'plan','operation_id'} and type(args['plan']) is dict,
                'Нужен подтверждённый план NIC.')
        self.runtime=runtime
        require(not {'operation_id','mac','device_id','netdev_id'}.intersection(args['plan']),
                'Идентификаторы и MAC назначает менеджер.')
        self.request=request_for(args['plan'],args['operation_id'])
        self.op=self.request['operation_id']

    def prepare(self,row,journal):
        plan=selection(row,journal,find_slot(journal,self.request))
        require(plan and request_for(plan,self.op)==self.request,'План NIC устарел.')
        self.name=plan['vm_id']
        self.host=self.runtime.host
        self.config=self.host.config(self.name)
        self.owner=journal['owned'][self.name]['identity']
        self.switch=journal['switches'][plan['network_id']]
        self.index=plan['port_id']
        self.manager=self.host.switch_manager()
        self.control=RelayControl(self.runtime.root,self.manager.helper)
        self.relay=None
        self.claimed=False
        self.check_identity()
        require(self.query('query-status').get('running') is True,'Сначала продолжи работу ВМ.')
        commands={c['name'] for c in self.query('query-commands')}
        require({'device_add','netdev_add','netdev_del','device_del','qom-get'}<=commands,'QMP не поддерживает горячую карту.')
        require(any(x['name']=='virtio-net-pci' for x in self.query('qom-list-types',{'implements':'device'})),
                'Модель VirtIO недоступна.')
        for name in row['members']:
            for adapter in self.host.config(name).get('network_adapters') or []:
                require((adapter.get('mac') or '').lower()!=self.request['mac'],'MAC уже задан в стенде.')
        require(all(a['binding']['mac']!=self.request['mac'] for a in journal.get('nic_attached',{}).values()),
                'MAC уже занят другой картой.')
        port=self.port()
        require(not port['connected'] and not port['authorized'] and not port.get('claim'),'Порт уже занят.')
        require(self.request['netdev_id']+':' not in vacant(self.query,self.request),'ID бэкенда занят.')
        return {k:v for k,v in self.request.items() if k!='operation_id'}

    def check_identity(self):
        require(self.host.identity(self.name,self.config)==self.owner,'Процесс QEMU изменился.')

    def query(self,cmd,args=None):
        return self.host.service.query(self.name,self.config,cmd,args,timeout=3)

    def port(self):
        port=self.manager.status(self.switch)['ports'][self.index]
        require(port['port']==self.switch['ports'][self.index],'Порт изменился.')
        return port

    def cleanup(self,backend):
        req=self.request
        self.check_identity()
        if backend:
            network=vacant(self.query,req)
            require(self.control.status(self.relay).get('guest_connected'),
                    'Владелец соединения бэкенда не подтверждён.')
            pattern=r'(?m)^\s*\\?\s*'+req['netdev_id']+r': index=\d+,type=stream,tcp:127\.0\.0\.1:'+str(self.relay['port'])+r'\s*$'
            require(re.search(pattern,network),'Не удалось подтвердить принадлежность бэкенда.')
            self.check_identity()
            self.query('netdev_del',dict(id=req['netdev_id']))
            require(req['netdev_id']+':' not in vacant(self.query,req),'Бэкенд ещё существует.')
        if self.relay:
            self.control.stop(self.relay)
            if self.claimed:
                self.manager.claim(self.switch,self.index,self.relay,self.op,release=True)
                require(self.port().get('claim')!=self.op,'Резерв ещё активен.')

    def drive(self,step):
        from vm_stand_runtime import reserve
        req=self.request
        backend=False
        uncertain=False
        try:
            with reserve() as lease:
                port=lease.getsockname()[1]
            self.relay=self.control.launch(port,lambda rec:step('intent',relay=rec),temporary_nic=True)
            self.control.authorize(self.relay,self.owner)
            self.claimed=True
            self.manager.claim(self.switch,self.index,self.relay,self.op)
            step('reserved')
            self.check_identity()
            uncertain=True
            self.query('netdev_add',dict(type='stream',id=req['netdev_id'],server=False,
                       addr=dict(type='inet',host='127.0.0.1',port=str(port))))
            backend=True
            uncertain=False
            deadline=time.monotonic()+5
            while not self.control.status(self.relay).get('guest_connected'):
                require(time.monotonic()<deadline,'Помощник не подтвердил подключение QEMU.')
                time.sleep(.05)
            target=dict(kind='switch',network=req['network_id'],port=self.switch['ports'][self.index],
                        pid=self.switch['pid'],created=self.switch['created'])
            state=self.control.move(self.relay,self.op,0,target)
            if getattr(self,'initial_cable',True) is False:
                self.control._command(self.relay,'cable',epoch=state['epoch'],cable_epoch=state['cable_epoch'],up=False)
            step('backend_ready')
            self.check_identity()
            require(req['netdev_id']+':' in vacant(self.query,req),'Бэкенд недоступен.')
            require(self.port().get('claim')==self.op,'Потерян резерв сети.')
            uncertain=True
            self.query('device_add',dict(driver=req['model'],id=req['device_id'],netdev=req['netdev_id'],
                       mac=req['mac'],bus=req['slot'],addr='0x0'))
            self.check_identity()
            require(inspect_card(req,self.query,self.port(),self.op)=='attached','Требуется сверка новой карты.')
            step('attached')
        except (ValueError,OSError) as exc:
            # Only a definitive QMP rejection authorizes rollback after submission.
            if uncertain and not str(exc).startswith(('QMP device_add failed:','QMP netdev_add failed:')):
                raise NicConflict('Исход NIC неизвестен. Выполни сверку стенда.') from exc
            self.cleanup(backend)
            step('rejected',str(exc))

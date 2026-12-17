"""One ownership and recovery boundary per prepared VirtIO adapter."""
from vm_network_plan import initial,preferences,address
import time
import uuid
from vm_hot_network import RelayControl, RelayOutcomeUnknown
from vm_stands import identifier


def slots(row, endpoint):
    if not isinstance(endpoint,dict) or set(endpoint)!={'vm','nic'}:
        raise ValueError('Выбери один сетевой адаптер.')
    groups=[g for g in row.get('switches',[]) if 'segments' not in g]
    home=next((g for g in groups if endpoint in g['members']),None)
    if not home:raise ValueError('Нужен адаптер обычного коммутатора без VLAN.')
    result={home['id']:home['members'].index(endpoint)}
    for g in groups:
        if len(g['members'])<64 and all(e['vm']!=endpoint['vm'] for e in g['members']):
            result[g['id']]=len(g['members'])
    return result


def selection(row,configs):
    from vm_live_nic import MODELS
    return [dict(vm=e['vm'],nic=e['nic'],mac=n['mac'],name=g['name'])
            for g in row.get('switches',[]) if 'segments' not in g for e in g['members']
            for n in configs[e['vm']].get('network_adapters',[]) or []
            if n.get('id')==e['nic'] and n.get('model','virtio-net-pci') in MODELS and n.get('mac')]


class HotSession:
    def __init__(self,runtime,row,journal,route=None):
        self.runtime=runtime
        self.row=row
        self.journal=journal
        self.hot=route or journal['hot']
        self.targets=self.hot.get('targets')
        if not self.targets:
            names={g['id']:g['name'] for g in row['switches']}
            self.targets={k:dict(network=k,index=i,name=names[k]) for k,i in slots(row,self.hot['endpoint']).items()}
        self.ports={k:t['index'] for k,t in self.targets.items()}
        self.manager=runtime.host.switch_manager()
        self.control=RelayControl(runtime.root,self.manager.helper)
        self.record=self.hot.get('relay')

    def save(self):
        self.runtime._journal(self.row['id'],self.journal)

    def start(self,port):
        def persist(record):
            self.record=self.hot['relay']=record
            self.save()
        self.control.launch(port,persist)

    def attach(self,identity):
        state=self.control.authorize(self.record,identity)
        deadline=time.monotonic()+5
        while not state.get('guest_connected'):
            if time.monotonic()>=deadline:raise TimeoutError('Нет подключения QEMU к помощнику.')
            time.sleep(.05)
            state=self.control.status(self.record)
        self.hot['guest']=identity
        self.save()
        choice,up=initial(self.journal,self.hot) if 'home' in self.hot else (next(iter(self.ports)),True)
        if not up:state=self.cable(state,False)
        return self.move(choice,state)

    def cable(self,state,up):
        if type(up) is not bool or 'cable_epoch' not in state:
            raise ValueError('Требуется новый запуск с поддержкой кабеля.')
        return self.control._command(self.record,'cable',epoch=state['epoch'],
                    cable_epoch=state['cable_epoch'],up=up)['route']

    def reconcile(self):
        state=self.control.status(self.record)
        intent=self.hot.get('intent')
        if intent:
            if self.control._matches(state,intent['operation'],intent['epoch'],intent['target']):
                self.commit(state,intent['choice'])
            elif (state['epoch'],state['operation'])==(intent['epoch'],intent['previous']):
                if intent['choice'] not in ('nat','external'):
                    switch=self.journal['switches'][self.targets[intent['choice']]['network']]
                    if switch['run_id']!=intent['run']:raise RelayOutcomeUnknown('Коммутатор изменился.')
                    self.manager.claim(switch,self.ports[intent['choice']],self.record,intent['operation'],release=True)
                self.hot.pop('intent')
                self.save()
            else:raise RelayOutcomeUnknown('Исход перехода не подтверждён.')
        saved=self.hot.get('route')
        if (saved or state['epoch']) and (not saved or any(saved.get(k)!=state.get(k) for k in ('epoch','operation','target'))):
            raise RelayOutcomeUnknown('Маршрут отличается от сохранённого.')
        if state.get('connected') and self.hot.get('choice') in self.ports:
            key=self.hot['choice']
            switch=self.journal['switches'][self.targets[key]['network']]
            port=self.manager.status(switch)['ports'][self.ports[key]]
            if (not port['connected'] or port.get('claim')!=state['operation'] or
                    port.get('access_vlan')!=self.targets[key].get('vlan')):
                raise RelayOutcomeUnknown('Коммутатор не подтвердил резерв.')
        return state

    def commit(self,state,choice):
        self.hot.update(route={k:state[k] for k in ('epoch','operation','target')},choice=choice)
        self.hot.pop('intent',None)
        self.save()

    def move(self,choice,state):
        if not state.get('guest_connected'):raise ValueError('Гость отключён от помощника.')
        if self.hot.get('intent'):raise RelayOutcomeUnknown('Сначала сверь последнее переключение.')
        if self.hot.get('choice')==choice and state.get('connected'):return state
        op=uuid.uuid4().hex
        run=None
        if choice in ('nat','external'):
            options=dict(external=True,rules=';'.join(self.hot.get('rules',[]))) if choice=='external' else {}
            target=self.control._command(self.record,'prepare-nat',operation=op,**options)['target']
            if target['kind']!='nat' or target['network']!=op:raise ValueError('Неверная цель NAT.')
            deadline=time.monotonic()+4
            while not self.runtime.host.listener(target['port'],target):
                if not self.runtime.host.alive(target):raise ValueError('NAT завершился. Проверь свободную память и конфликты пробросов портов.')
                if time.monotonic()>=deadline:raise TimeoutError('Помощник NAT не готов.')
                time.sleep(.05)
        else:
            index=self.ports[identifier(choice)]
            network=self.targets[choice]['network']
            switch=self.journal['switches'][network]
            if self.targets[choice].get('vlan') is not None:
                if self.manager.status(switch)['ports'][index].get('access_vlan')!=self.targets[choice]['vlan']:
                    raise ValueError('Назначение Access изменилось.')
            run=switch['run_id']
            target=dict(kind='switch',network=network,port=switch['ports'][index],
                        pid=switch['pid'],created=switch['created'])
        self.hot['intent']=dict(operation=op,epoch=state['epoch'],previous=state['operation'],
                                target=target,choice=choice,run=run)
        self.save()
        try:
            if run:self.manager.claim(switch,index,self.record,op)
            observed=self.control.move(self.record,op,state['epoch'],target)
        except (ValueError,OSError):
            observed=self.reconcile()
            if observed['operation']!=op:raise
            return observed
        self.commit(observed,choice)
        return observed

    def describe(self,state):
        targets=[dict(id=k,name=t['name']) for k,t in self.targets.items()]
        targets.extend([dict(id='nat',name='NAT · изолированный'),dict(id='external',name='NAT · выход наружу')])
        choice=self.hot.get('choice')
        saved=preferences(self.journal,self.hot)
        labels={t['id']:t['name'] for t in targets}
        return dict(endpoint=self.hot['endpoint'],mac=self.hot['mac'],choice=choice,
                    targets=targets,epoch=state['epoch'],operation=state['operation'],run=self.record['run_id'],
                    connected=bool(state.get('connected') and state.get('guest_connected')),
                    cable=state.get('cable'),cable_epoch=state.get('cable_epoch'),
                    label=labels.get(choice,'?'),rules=self.hot.get('rules',[]),dropped=self.hot.get('dropped',0),
                    saved=labels.get(saved.get('choice',self.hot.get('home')),'по схеме'),
                    saved_cable=saved.get('cable',True),guest_connectivity='not-tested')

    def apply(self,args):
        changes=[k for k in ('target','up','save_only') if k in args]
        # An abandoned intent may be resolved only by a separate read.
        if changes and self.hot.get('intent'):
            raise RelayOutcomeUnknown('Исход неизвестен. Сначала выполни сверку.')
        state=self.reconcile()
        if not changes:return self.describe(state)
        if (len(changes)!=1 or args.get('run')!=self.record['run_id'] or args.get('epoch')!=state['epoch']
                or args.get('operation')!=state['operation'] or ('home' in self.hot and
                (args.get('cable_epoch')!=state.get('cable_epoch') or args.get('endpoint')!=self.hot['endpoint']))):
            raise ValueError('Подключение изменилось. Сначала обнови состояние.')
        target=args.get('target')
        if 'target' in args and target not in (*self.ports,'nat','external'):
            raise ValueError('Сеть недоступна.')
        if target=='external' and args.get('allow_external') is not True:
            raise ValueError('Подтверди выход наружу.')
        if (args.get('save') or 'save_only' in args) and 'home' not in self.hot:
            raise ValueError('Для сохранения нужен обычный подготовленный запуск стенда.')
        before=state
        try:
            if 'up' in args:state=self.cable(state,args['up'])
            elif target:state=self.move(target,state)
        except (ValueError,OSError) as exc:
            try:state=self.reconcile()
            except (ValueError,OSError) as lost:
                raise RelayOutcomeUnknown('Исход неизвестен. Сначала выполни сверку.') from lost
            if (state['epoch'],state.get('cable_epoch'))==(before['epoch'],before.get('cable_epoch')):
                old=self.describe(state)
                raise ValueError('Отказ. Прежний маршрут: '+old['label']+
                                 (' · связь потеряна' if not old['connected'] else '')+'. '+str(exc)) from exc
            if (target and self.hot.get('choice')!=target) or ('up' in args and args['up']!=state.get('cable')):
                raise RelayOutcomeUnknown('Состояние изменилось. Сначала выполни сверку.') from exc
        result=self.describe(state)
        if args.get('save') is True or 'save_only' in args:
            if not result['connected'] or result['choice'] is None:
                raise ValueError('Маршрут не подтверждён.')
            if result['choice']=='external' and args.get('allow_external') is not True:
                raise ValueError('Подтверди внешний NAT для следующего запуска.')
            key=address(self.hot['endpoint'])
            self.journal.setdefault('saved_routes',{})[key]=dict(choice=result['choice'],mac=result['mac'],
                                            cable=result['cable'],rules=result['rules'])
            try:self.save()
            except (ValueError,OSError) as exc:
                return dict(result,save_error=str(exc))
            result=self.describe(state)
        return result

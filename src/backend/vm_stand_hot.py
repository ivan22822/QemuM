"""One opt-in, per-run VirtIO uplink. Never rewrite a VM or the saved topology."""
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
    return [dict(vm=e['vm'],nic=e['nic'],mac=n['mac'],name=g['name'])
            for g in row.get('switches',[]) if 'segments' not in g for e in g['members']
            for n in configs[e['vm']].get('network_adapters',[]) or []
            if n.get('id')==e['nic'] and n.get('model')=='virtio-net-pci' and n.get('mac')]


class HotSession:
    def __init__(self,runtime,row,journal):
        self.runtime=runtime
        self.row=row
        self.journal=journal
        self.hot=journal['hot']
        self.ports=slots(row,self.hot['endpoint'])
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
        return self.move(next(iter(self.ports)),state)

    def reconcile(self):
        state=self.control.status(self.record)
        intent=self.hot.get('intent')
        if intent:
            if self.control._matches(state,intent['operation'],intent['epoch'],intent['target']):
                self.commit(state,intent['choice'])
            elif (state['epoch'],state['operation'])==(intent['epoch'],intent['previous']):
                if intent['choice']!='nat':
                    switch=self.journal['switches'][intent['choice']]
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
            switch=self.journal['switches'][key]
            port=self.manager.status(switch)['ports'][self.ports[key]]
            if not port['connected'] or port.get('claim')!=state['operation']:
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
        if choice=='nat':
            target=self.control._command(self.record,'prepare-nat',operation=op)['target']
            if target['kind']!='nat' or target['network']!=op:raise ValueError('Неверная цель NAT.')
            deadline=time.monotonic()+4
            while not self.runtime.host.listener(target['port'],target):
                if time.monotonic()>=deadline:raise TimeoutError('Помощник NAT не готов.')
                time.sleep(.05)
        else:
            index=self.ports[identifier(choice)]
            switch=self.journal['switches'][choice]
            run=switch['run_id']
            target=dict(kind='switch',network=choice,port=switch['ports'][index],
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
        targets=[dict(id=g['id'],name=g['name']) for g in self.row['switches'] if g['id'] in self.ports]
        targets.append(dict(id='nat',name='NAT · только локальный шлюз'))
        return dict(endpoint=self.hot['endpoint'],mac=self.hot['mac'],choice=self.hot.get('choice'),
                    targets=targets,epoch=state['epoch'],operation=state['operation'],run=self.record['run_id'],
                    connected=bool(state.get('connected') and state.get('guest_connected')),
                    guest_connectivity='not-tested')

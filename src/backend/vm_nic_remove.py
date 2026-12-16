"""Removal of an owned temporary NIC. A retry never reissues device_del."""
import re
from copy import deepcopy
import vm
from vm_hot_network import RelayControl
from vm_nic_add import Addition, require, selection, vacant, find_slot, active_key
from vm_nic_hotplug import binding, inspect_card, validate
from vm_stands import identifier


def preview(row,journal,slot=None):
    slot=slot or journal.get('nic_slot')
    plan=selection(row,journal,slot)
    if not plan:
        return None
    active=journal.get('nic_attached',{}).get(active_key(plan))
    if not active or journal.get('nic_pending'):
        return None
    saved=active['binding']
    if any(saved.get(k)!=v for k,v in binding(plan).items()):
        return None
    plan=dict(saved,action='remove',plan_revision=row['revision'])
    return dict(plan=plan,network_name=slot['network_name'],
                warning=(f"{plan['vm_id']} · {plan['device_id']} · {plan['mac']} · "
                         f"{slot['network_name']}. "
                         "Связь через карту и зависящие от неё пробросы прервутся. "
                         "Аренда DHCP может сохраняться до истечения срока. "
                         "Проверь другой канал управления. Маршрут гостя неизвестен. "
                         "Загрузочные карты меняются после выключения."))


class Removal(Addition):
    def __init__(self,runtime,args):
        require(type(args) is dict and set(args)=={'plan','operation_id','confirm'}
                and type(args['plan']) is dict and 'operation_id' not in args['plan'],
                'Требуется план удаления временной карты.')
        self.runtime=runtime
        self.request=dict(args['plan'],operation_id=identifier(args['operation_id']))
        validate(self.request)
        require(self.request['action']=='remove' and args['confirm']==self.request['mac'],
                'Подтверди MAC удаляемой временной карты.')

    def load(self,journal,record):
        req=self.request
        self.name=req['vm_id']
        self.host=self.runtime.host
        self.config=self.host.config(self.name)
        self.owner=journal['owned'][self.name]['identity']
        self.switch=journal['switches'][req['network_id']]
        self.index=req['port_id']
        self.manager=self.host.switch_manager()
        self.control=RelayControl(self.runtime.root,self.manager.helper)
        self.op=record['request']['operation_id']
        require(record['identity']==self.owner and binding(record['request'])==binding(req)
                and record['request']['action']=='add','Нет записи о владельце карты.')
        self.relay=record.get('relay')
        self.check_identity()

    def prepare(self,row,journal):
        offer=preview(row,journal,find_slot(journal,self.request))
        require(offer and dict(offer['plan'],operation_id=self.request['operation_id'])==self.request,
                'Выбери временную карту текущего запуска. Другие карты меняются после остановки.')
        active=journal['nic_attached'][active_key(self.request)]
        self.load(journal,journal['nic_operations'][active['claim']])
        return offer['plan']

    def check_relay(self):
        require(self.relay and not self.relay.get('pending'),'Помощник не подтверждён.')
        status=self.control.status(self.relay)
        target=dict(kind='switch',network=self.request['network_id'],port=self.switch['ports'][self.index],
                    pid=self.switch['pid'],created=self.switch['created'])
        require(status.get('operation')==self.op and status.get('target')==target
                and status.get('connected') and self.port().get('claim')==self.op,
                'Изменился владелец порта или маршрут.')

    def assert_attached(self):
        self.check_identity()
        self.check_relay()
        require(inspect_card(dict(self.request,action='add'),self.query,self.port(),self.op)=='attached',
                'QEMU не подтвердил принадлежность устройства.')
        network=self.query('human-monitor-command',{'command-line':'info network'})
        require(len(re.findall(r': index=\d+,type=nic,',network))>=2,
                'Последний адаптер можно изменить после выключения.')
        self.check_identity()

    def finish_cleanup(self):
        """Called only under both locks, after confirming the old device is absent."""
        self.check_identity()
        network=vacant(self.query,self.request)
        net=self.request['netdev_id']
        port=self.port()
        require(port.get('claim') in (None,self.op),'Порт уже принадлежит другой операции.')
        if net+':' in network:
            require(self.relay and not self.relay.get('pending'),'Нет владельца бэкенда.')
            endpoint=r'(?m)^\s*'+re.escape(net)+r': index=\d+,type=stream,tcp:127\.0\.0\.1:'+str(self.relay['port'])+r'\s*$'
            require(re.search(endpoint,network),'Бэкенд занят или принадлежит другому подключению.')
            if self.request['action']=='remove':
                self.check_relay()
            require(self.control.status(self.relay).get('guest_connected'),'Нет связи с QEMU.')
            self.check_identity()
            self.query('netdev_del',dict(id=net))
            require(net+':' not in vacant(self.query,self.request),'Бэкенд ещё существует.')
        if self.relay and not self.relay.get('pending'):
            if self.control.check(self.relay):
                self.control.stop(self.relay)
            if self.port().get('claim')==self.op:
                self.manager.claim(self.switch,self.index,self.relay,self.op,release=True)
        self.check_identity()
        expected='detached' if self.request['action']=='remove' else 'rejected'
        require(inspect_card(self.request,self.query,self.port(),self.op)==expected,
                'Очистка ещё не подтверждена.')
        return expected

    def unplug(self):
        return vm.qmp_command(self.name,vm.checked_qmp_port(self.name,self.config),'device_del',
                              {'id':self.request['device_id']},timeout=12,unplug_event=True)

    def drive(self,step):
        self.assert_attached()
        step('removal_pending')
        try:
            event=self.unplug()
        except (ValueError,OSError) as exc:
            event='rejected' if str(exc).startswith('QMP device_del failed:') else 'unconfirmed'
        if event in ('DEVICE_UNPLUG_GUEST_ERROR','rejected'):
            self.assert_attached()
            step('refused',event)
            return
        try:
            self.check_identity()
            vacant(self.query,self.request)
        except (ValueError,OSError):
            # Leave the reservation intact. A delayed event can still arrive.
            return
        step('device_absent')
        self.finish_cleanup()
        step('detached')

    def repair(self,journal,old):
        if self.request['action']=='add':
            original=old
        else:
            active=journal['nic_attached'][active_key(self.request)]
            original=journal['nic_operations'][active['claim']]
        self.load(journal,original)
        outcome=self.runtime._nic_observe(journal,old)
        if outcome=='attached':
            return outcome
        if old['state']=='intent' and self.request['action']=='remove':
            self.assert_attached()
            return 'refused'
        # No device deletion here. Re-observe the slot before any cleanup.
        return self.finish_cleanup()


def recover(runtime,args):
    require(type(args) is dict and set(args)=={'id','operation_id','confirm'}
            and args['confirm']==args['operation_id'],'Подтверди операцию очистки.')
    key=identifier(args['id'])
    op=identifier(args['operation_id'])
    journal=runtime._journal(key)
    require(journal.get('nic_pending')==op,'Операция уже завершена или изменилась.')
    req=deepcopy(journal['nic_operations'][op]['request'])
    require(req['stand_id']==key and req['operation_id']==op,'Запись не соответствует операции.')
    worker=Removal.__new__(Removal)
    worker.runtime=runtime
    worker.request=req
    return runtime._nic_operation(req,prepare=None,drive=None,repair=worker.repair)

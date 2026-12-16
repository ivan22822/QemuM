"""5B temporary stand NIC operations. Plans and transitions are backend-only."""
from copy import deepcopy
import json
import re
import hashlib
import os
from pathlib import Path
import tempfile
from vm_stands import identifier

FIELDS = set('stand_id vm_id vm_epoch run_id plan_revision network_id port_id device_id '
             'netdev_id mac model slot mode action operation_id'.split())
FINAL = {'attached', 'detached', 'rejected', 'refused'}
NEXT = {
    'add': {'intent': {'reserved', 'rejected'}, 'reserved': {'backend_ready', 'rejected'},
            'backend_ready': {'attached', 'rejected'}},
    'remove': {'intent': {'removal_pending', 'refused'},
               'removal_pending': {'device_absent', 'refused'},
               'device_absent': {'detached'}},
}


class NicConflict(ValueError):
    pass


def epoch(identity):
    return hashlib.sha256(f"{identity['pid']}:{identity['created']}".encode()).hexdigest()


def index_path(root, name):
    return Path(root)/'stand-runtime'/'nic-index'/hashlib.sha256(name.casefold().encode()).hexdigest()


def register(runtime, key, name):
    # Create the pointer before intent. A crash here leaves no pending mutation.
    path = index_path(runtime.root,name)/identifier(key)
    runtime.store.safe(path)
    path.parent.mkdir(parents=True,exist_ok=True)
    path.touch(exist_ok=True)


def vm_guard(machines, name):
    """Called under the VM mutex. Also catches an abandoned transaction."""
    root = Path(machines).parent
    directory = index_path(root,name)
    if not directory.exists():
        return
    for marker in directory.iterdir():
        path = root/'stand-runtime'/(identifier(marker.name)+'.json')
        if path.is_symlink() or path.stat().st_size>2*1024*1024 or path.stat().st_nlink!=1:
            raise NicConflict('Проверь журнал стенда.')
        data = json.loads(path.read_text(encoding='utf-8'))
        pending = data.get('nic_pending')
        if pending is None:
            continue
        target = data.get('nic_operations',{}).get(pending,{}).get('request',{}).get('vm_id')
        if not target or target.casefold()==name.casefold():
            raise NicConflict('Сначала выполни сверку стенда для адаптера ВМ '+name)


def inspect_card(request, query, port, claim):
    """Read-only reconciliation. A missing event or a partial match is inconclusive."""
    dev, net = request['device_id'], request['netdev_id']
    pci = query('query-pci')
    if not isinstance(pci,list) or not pci:
        return 'unknown'
    bridges = [d['pci_bridge'] for bus in pci for d in bus['devices']
               if d.get('qdev_id')==request['slot'] and 'pci_bridge' in d]
    if len(bridges)!=1:
        return 'unknown'
    children = bridges[0].get('devices',[])
    objects = query('qom-list',{'path':'/machine/peripheral'})
    if not isinstance(objects,list) or not any(x['name']==request['slot'] for x in objects):
        return 'unknown'
    devices = [x for x in objects if x['name']==dev]
    network = query('human-monitor-command',{'command-line':'info network'})
    if not isinstance(network,str) or not re.search(r'(?m)\S+: index=\d+,type=nic,',network):
        return 'unknown'
    backend = re.search(r'(?m)^\s*\\?\s*'+re.escape(net)+r': index=\d+,type=stream,',network)
    if not devices and not children:
        if (net+':' in network or dev+':' in network or request['mac'] in network.lower()
                or port.get('claim') or port.get('connected') is not False
                or port.get('authorized') is not False):
            return 'unknown'
        return 'detached' if request['action']=='remove' else 'rejected'
    if (len(devices)!=1 or devices[0].get('type')!='child<virtio-net-pci>'
            or len(children)!=1 or children[0].get('qdev_id')!=dev
            or children[0].get('slot')!=0 or children[0].get('function')!=0
            or not backend or not claim or port.get('claim')!=claim
            or port.get('connected') is not True or port.get('authorized') is not True):
        return 'unknown'
    path = '/machine/peripheral/'+dev
    mac = query('qom-get',{'path':path,'property':'mac'})
    link = query('qom-get',{'path':path,'property':'netdev'})
    if not isinstance(mac,str) or mac.lower()!=request['mac'] or link!=net:
        return 'unknown'
    # A guest may still acknowledge a pending unplug. Never infer refusal from presence.
    return 'attached' if request['action']=='add' else 'unknown'


def archive(runtime, key, journal):
    """Archive only after all original owners and their switch runs have ended."""
    records = journal.get('nic_operations',{})
    if not records:
        return
    retired = {}
    for op,item in records.items():
        if runtime.host.alive(item['identity']):
            continue
        req = item['request']
        switch = journal.get('switches',{}).get(req['network_id'])
        if switch and switch['run_id']==req['run_id'] and runtime.host.switch_manager().check(switch):
            port = runtime.host.switch_manager().status(switch)['ports'][req['port_id']]
            if port['connected'] or port.get('claim') or port.get('authorized') is not False:
                continue
        retired[op] = item
    if not retired:
        return
    payload = json.dumps(retired,sort_keys=True,ensure_ascii=False).encode('utf-8')
    folder = runtime.root/'stand-runtime'/'nic-history'/identifier(key)
    path = folder/(hashlib.sha256(payload).hexdigest()+'.json')
    runtime.store.safe(path)
    folder.mkdir(parents=True,exist_ok=True)
    temp = None
    try:
        with tempfile.NamedTemporaryFile(dir=folder,delete=False) as stream:
            temp = Path(stream.name)
            stream.write(payload)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temp,path)
    finally:
        if temp is not None:
            temp.unlink(missing_ok=True)
    for op in retired:
        del records[op]
        if journal.get('nic_pending')==op:
            journal.pop('nic_pending')
    for name,active in list(journal.get('nic_attached',{}).items()):
        if active['claim'] in retired:
            del journal['nic_attached'][name]
    if not records:
        journal.pop('nic_operations')


def active_key(request):
    return request['vm_id']+('' if request['slot']=='rp1' else '/'+request['slot'])


def validate(request):
    if type(request) is not dict or set(request) != FIELDS:
        raise NicConflict('Некорректный состав запроса NIC.')
    for key in FIELDS - {'port_id','plan_revision'}:
        if type(request[key]) is not str or not 1 <= len(request[key]) <= 255:
            raise NicConflict('Некорректное поле NIC: '+key)
    for key in ('operation_id','stand_id','network_id','run_id'):
        identifier(request[key])
    if not re.fullmatch('[a-f0-9]{64}',request['vm_epoch']):
        raise NicConflict('Некорректный запуск ВМ.')
    for key in ('port_id','plan_revision'):
        if type(request[key]) is not int or request[key] < 0:
            raise NicConflict('Некорректный номер порта или ревизия.')
    for key in ('device_id','netdev_id'):
        if not re.fullmatch(r'[A-Za-z][A-Za-z0-9_.-]{0,62}',request[key]):
            raise NicConflict('Некорректный ID устройства.')
    if request['device_id'] == request['netdev_id']:
        raise NicConflict('ID карты и бэкенда совпадают.')
    mac = request['mac']
    if (not re.fullmatch(r'(?:[0-9a-f]{2}:){5}[0-9a-f]{2}',mac)
            or int(mac[:2],16) & 1 or not int(mac.replace(':',''),16)):
        raise NicConflict('Нужен индивидуальный MAC.')
    if (request['action'] not in NEXT or request['mode'] != 'temporary'
            or request['model'] != 'virtio-net-pci' or request['slot'] not in ('rp1','rp2')):
        raise NicConflict('Доступна только временная VirtIO-карта на подготовленном PCIe-порту.')


def guard(journal):
    records = journal.get('nic_operations',{})
    if not isinstance(records,dict) or any(not isinstance(r,dict) or r.get('state') not in FINAL
                                           for r in records.values()) or journal.get('nic_pending') is not None:
        raise NicConflict('Сначала сверь незавершённую операцию адаптера.')


def reply(record):
    state = record['state']
    return dict(operation_id=record['request']['operation_id'],state=state,
                guest='unknown',save='temporary',next_launch='unchanged',
                recovery='none' if state in FINAL else 'reconcile',
                retry=False,reason=record.get('reason',''))


def binding(request):
    return {k:v for k,v in request.items() if k not in ('operation_id','action','plan_revision')}


def execute(journal, request, plan, identity, write, drive, observe):
    """Called under both locks. drive(checkpoint) mutates QEMU only on first execution.

    Ordinary retries only observe live state. Explicit cleanup uses a separate RPC.
    Any unfinished operation, including
    a write failure after a command, stays fenced until independently confirmed.
    """
    validate(request)
    if request['vm_epoch'] != epoch(identity):
        raise NicConflict('Запуск ВМ изменился.')
    request = deepcopy(request)
    op = request['operation_id']
    vm = active_key(request)
    records = journal.get('nic_operations',{})
    old = records.get(op)
    pending = journal.get('nic_pending')
    if old is not None:
        if old['request'] != request or old['identity'] != identity:
            raise NicConflict('ID операции занят другим запросом или запуском.')
        if old['state'] in FINAL:
            return reply(old)
        if pending != op:
            raise NicConflict('Нарушена связь операции с журналом.')
    else:
        guard(journal)
        # Match a server-generated plan, never trust IDs or a port from the UI.
        if plan != {k:v for k,v in request.items() if k!='operation_id'}:
            raise NicConflict('План адаптера изменился.')
        active = journal.get('nic_attached',{}).get(vm)
        if request['action']=='remove':
            if not active or active['identity']!=identity or active['binding']!=binding(request):
                raise NicConflict('Удалять можно только свою временную карту.')
        elif active:
            raise NicConflict('Слот уже принадлежит временной карте.')
        if len(records)>=256:
            raise NicConflict('Лимит журнала NIC. После выключения выполни сверку стенда.')

    def persist(record):
        snapshot = deepcopy(journal)
        snapshot.setdefault('nic_operations',{})[op] = record
        state = record['state']
        if state in FINAL:
            snapshot.pop('nic_pending',None)
            if state=='attached':
                snapshot.setdefault('nic_attached',{})[vm] = dict(identity=identity,binding=binding(request),claim=op)
            elif state=='detached':
                del snapshot['nic_attached'][vm]
        else:
            snapshot['nic_pending'] = op
        if len(json.dumps(snapshot,ensure_ascii=False).encode('utf-8')) > 1800*1024:
            raise NicConflict('Недостаточно места в журнале NIC.')
        write(snapshot)
        journal.clear()
        journal.update(snapshot)

    if old is not None:
        result = observe(deepcopy(old))
        # A separate, explicitly confirmed recovery can only clean unused resources.
        allowed = {'add': {'attached','rejected'}, 'remove': {'detached','refused'}}
        if result not in allowed[request['action']]:
            return reply(dict(old,state='unknown',reason='unconfirmed'))
        record = dict(old,state=result,reason='reconciled')
        persist(record)
        return reply(record)

    record = dict(request=request,identity=deepcopy(identity),state='intent')
    persist(record)

    def checkpoint(state, reason='', *, relay=None):
        nonlocal record
        if relay is not None:
            if state!='intent' or record['state']!='intent' or request['action']!='add':
                raise NicConflict('Неожиданный запуск помощника.')
            updated=dict(record,relay=deepcopy(relay))
            persist(updated)
            record=updated
            return
        if state not in NEXT[request['action']].get(record['state'],set()):
            raise NicConflict('Нарушена последовательность операции NIC.')
        updated = dict(record,state=state,reason=str(reason)[:160])
        persist(updated)
        record = updated

    drive(checkpoint)
    return reply(record)

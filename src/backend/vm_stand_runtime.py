"""Confirmed stand plans, cancellable sequential jobs and identity-bound ownership.

No shells and no automatic rollback/kill. Cancellation leaves started guests alive.
Socket listeners are inspected through the OS owner table, never probed by connecting.
"""
from contextlib import ExitStack,contextmanager,nullcontext
from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import socket
import tempfile
import threading
import time
import uuid

from vm_stands import Store, identifier, replace_file
from vm_stand_plan import switch_vlan_ports, upgrade, plan as topology_plan,switch_port
from vm_runtime import vm_lock, watch_qmp_process


class Conflict(ValueError): pass
class Unknown(ValueError): pass
class Cancelled(Exception): pass


def fingerprint(value):
    return hashlib.sha256(json.dumps(value,sort_keys=True,ensure_ascii=False).encode()).hexdigest()


def reserve(port=0):
    handle=socket.socket(socket.AF_INET,socket.SOCK_STREAM)
    try:
        if hasattr(socket,'SO_EXCLUSIVEADDRUSE'):handle.setsockopt(socket.SOL_SOCKET,socket.SO_EXCLUSIVEADDRUSE,1)
        handle.bind(('127.0.0.1',port))
        return handle
    except BaseException:
        handle.close();raise


class Host:
    def __init__(self,service):self.service=service;self._planning=threading.local()
    @contextmanager
    def planning(self):
        # Preview-only, request-local and thread-local. Execution must always
        # perform fresh process/QMP/storage checks, including after confirmation.
        previous=getattr(self._planning,'checks',None)
        self._planning.checks=dict(identities={},stopped=set(),probes={})
        try:yield
        finally:self._planning.checks=previous
    def _checks(self):return getattr(self._planning,'checks',None)
    def switch_manager(self):
        from vm_switch import Manager
        return Manager(self.service.root,getattr(self.service,'switch_helper',None))
    def _processes(self):
        from vm_backend import qemu_processes
        checks=self._checks()
        if checks is None:return qemu_processes()
        if 'processes' not in checks:checks['processes']=qemu_processes()
        return checks['processes']
    def _stopped(self,name,data,qmp_checked=False):
        checks=self._checks()
        if checks is None:return self.service.stopped(name,data)
        key=(name,fingerprint(data))
        if key in checks['stopped']:return
        from vm_storage import assert_stopped,media
        def query():
            if qmp_checked:raise ConnectionRefusedError()
            return self.service.query(name,data,timeout=.4)
        assert_stopped(name,media(data),query,self._processes)
        checks['stopped'].add(key)
    def config(self,name):
        import vm
        return vm.load(name)
    def config_hash(self,name):
        import vm
        return hashlib.sha256(vm.config_path(name).read_bytes()).hexdigest()
    def lock(self,name):
        import vm
        return vm_lock(vm.ROOT,name)
    def identity(self,name,data):
        checks=self._checks();key=(name,fingerprint(data))
        if checks is None:return self._identity(name,data)
        if key not in checks['identities']:checks['identities'][key]=self._identity(name,data)
        return deepcopy(checks['identities'][key])
    def _identity(self,name,data):
        import vm
        # QMP validates the VM's name, OS handle anchors PID and creation time.
        try:
            status=self.service.query(name,data,timeout=.4)
            if status.get('status') not in ('running','paused','prelaunch'):raise Unknown('QEMU не готов: '+name+' / '+str(status.get('status')))
        except (ConnectionRefusedError,TimeoutError):
            # Windows may time out instead of refusing an unused loopback port.
            # Only a complete process/media inventory may prove the guest stopped.
            self._stopped(name,data,qmp_checked=True)
            return None
        except (OSError,ValueError) as error:raise Unknown('Не удалось подтвердить QMP '+name+': '+str(error)) from error
        with ExitStack() as stack:
            watcher=watch_qmp_process(vm.qmp_port(name,data));stack.callback(watcher.close)
            self.service.query(name,data,timeout=.4)
            after=watch_qmp_process(vm.qmp_port(name,data));stack.callback(after.close)
            if (after.pid,after.creation_time)!=(watcher.pid,watcher.creation_time):raise Unknown('Владелец QMP изменился во время проверки: '+name)
            if watcher.poll() is not None:raise Unknown('Процесс завершился во время проверки: '+name)
            return dict(pid=watcher.pid,created=watcher.creation_time)
    def alive(self,identity):
        from vm_runtime import ProcessWatcher
        try:watcher=ProcessWatcher(identity['pid'])
        except OSError as error:
            if getattr(error,'winerror',None)==87:return False
            raise Unknown('Недостаточно данных о процессе.') from error
        try:return watcher.creation_time==identity['created'] and watcher.poll() is None
        finally:watcher.close()
    def listener(self,port,identity):
        try:
            watcher=watch_qmp_process(port)
            try:return watcher.pid==identity['pid'] and watcher.creation_time==identity['created'] and watcher.poll() is None
            finally:watcher.close()
        except (ValueError,OSError):return False
    def connected(self,port,listener,connector):
        from vm_runtime import loopback_connection
        return self.alive(listener) and self.alive(connector) and loopback_connection(port,listener['pid'],connector['pid']) and self.alive(listener) and self.alive(connector)
    def preflight(self,name,data,running):
        import vm
        from vm_backend import normalized
        from vm_snapshot_store import assert_can_start
        from vm_storage import media
        from vm_profiles import choose
        normalized(deepcopy(data));vm.checked_qmp_port(name,data);assert_can_start(vm.ROOT,name)
        exe=vm.qemu_executable()
        if not Path(exe).is_file():raise ValueError('QEMU отсутствует.')
        for path,kind in media(data):
            if kind=='iso' and data.get('disk_path'):continue
            if not path.is_file():raise ValueError('Отсутствует образ '+name+': '+str(path))
        if not running:
            self._stopped(name,data)
            if vm.qmp_bind_error(vm.qmp_port(name,data)):raise Conflict('QMP-порт недоступен: '+name)
            checks=self._checks();stat=Path(exe).stat()
            key=(str(Path(exe).resolve()),stat.st_size,stat.st_mtime_ns,fingerprint({k:data.get(k) for k in ('launch_profile','launch_profile_settings')}))
            if checks is not None and key in checks['probes']:accelerator=checks['probes'][key]
            else:
                accelerator,_=choose(exe,data)
                if checks is not None:checks['probes'][key]=accelerator
            vm.build_args(name,data,accelerator=accelerator)
    def multicast_preflight(self,configs):
        import vm
        from vm_network import probe_multicast
        probe_multicast(vm.qemu_executable(),[nic for data in configs.values() for nic in data.get('network_adapters',[])])
    def ports(self,check_names=None):
        import vm
        from vm_network import forwarding
        occupied=set();owners={}
        def add(port,owner):
            if port in owners and check_names and owners[port].split()[0] in check_names and owner.split()[0] in check_names:raise Conflict('Конфликт портов '+str(port)+': '+owners[port]+' / '+owner)
            owners[port]=owner;occupied.add(port)
        for name in vm.entries():
            data=vm.load(name);add(vm.qmp_port(name,data),name+' QMP')
            if data.get('guest_agent_enabled') and data.get('guest_agent_port'):add(data['guest_agent_port'],name+' QGA')
            for nic in data.get('network_adapters',[]):
                for rule in nic.get('hostfwd',[]):
                    parsed=forwarding(rule)
                    if parsed[1]=='tcp':add(int(parsed[3]),name+' hostfwd')
                if nic.get('type')=='socket' and nic.get('mode')=='listen':add(nic.get('port',1234),name+' listener')
        return occupied
    def validate_ports(self,names):self.ports(set(names))
    def start(self,name,data,expected):
        from vm_runtime import ProcessWatcher
        result=self.service.start({'name':name},stand_data=data,expected_hash=expected)
        if 'pid' in result:
            watcher=ProcessWatcher(result['pid'])
            try:result['identity']=dict(pid=watcher.pid,created=watcher.creation_time)
            finally:watcher.close()
        return result
    def stop(self,name,force):
        return self.service.control({'name':name,'action':'quit' if force else 'shutdown','confirm':name})
    def assert_stopped(self,name):
        self.service.stopped(name,self.config(name))
    def capacity(self):
        import vm
        running=[];estimated=self._checks() is not None
        records=self._processes() if estimated else None
        for name in vm.entries():
            data=vm.load(name)
            if estimated:
                from vm_library import process_state
                # Resource totals are estimates, never proof of ownership or
                # permission to launch/stop a VM. Count uncertain rows conservatively.
                if process_state(name,data,records)!='stopped':running.append(data)
                continue
            try:
                if self.identity(name,data):running.append(data)
            except Unknown:pass
        available=None
        if os.name=='nt':
            import ctypes
            class Memory(ctypes.Structure):
                _fields_=[('length',ctypes.c_ulong),('load',ctypes.c_ulong)]+[(n,ctypes.c_ulonglong) for n in ('total','available','page_total','page_available','virtual_total','virtual_available','extended')]
            memory=Memory();memory.length=ctypes.sizeof(Memory)
            if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(memory)):available=memory.available//(1024*1024)
        return dict(host_cores=os.cpu_count(),available_ram_mb=available,running_ram_mb=sum(d.get('ram_mb',0) for d in running),running_cores=sum(d.get('cores',0) for d in running),estimated=estimated)


class Runtime:
    def __init__(self,root,host):
        self.root=Path(root);self.host=host;self.store=Store(root)
        self.guard=threading.RLock();self.plans={};self.jobs={};self.exports={};self.closed=False
    def _journal(self,key,value=None):
        path=self.root/'stand-runtime'/(identifier(key)+'.json');self.store.safe(path)
        if value is None:
            # An atomic writer or a Windows scanner can briefly deny a concurrent read.
            # Retry the same validated path; a persistent denial still fails closed.
            for attempt in range(6):
                try:
                    if path.exists() and (path.stat().st_nlink!=1 or path.stat().st_size>2*1024*1024):raise Unknown('Недопустимый журнал стенда.')
                    result=json.loads(path.read_text(encoding='utf-8')) if path.exists() else dict(owned={},ports={})
                    break
                except PermissionError:
                    if os.name!='nt' or attempt==5:raise
                    time.sleep(.02*(attempt+1))
            if not isinstance(result,dict) or not isinstance(result.get('switches',{}),dict) or len(result.get('switches',{}))>32:raise Unknown('Повреждён журнал общих сетей.')
            for key,record in result.get('switches',{}).items():
                try:
                    identifier(key);identifier(record['run_id'])
                    if record['protocol']!=1 or record['network_id']!=key or record['pipe']!='qemum-switch-'+record['run_id'] or not isinstance(record['ports'],list) or not 2<=len(record['ports'])<=64 or any(type(p) is not int or not 1024<=p<=65535 for p in record['ports']) or len(set(record['ports']))!=len(record['ports']) or not isinstance(record['executable'],str) or not isinstance(record['sha256'],str) or len(record['sha256'])!=64:raise ValueError()
                    if not record.get('pending') and (type(record['pid']) is not int or record['pid']<=0 or type(record['created']) is not int or record['created']<=0):raise ValueError()
                except (KeyError,TypeError,ValueError):raise Unknown('Повреждена идентичность коммутатора; журнал не изменён.')
            if not isinstance(result,dict) or not isinstance(result.get('owned',{}),dict) or not isinstance(result.get('ports',{}),dict) or not isinstance(result.get('history',[]),list) or len(result.get('history',[]))>20 or ('current' in result and not isinstance(result['current'],dict)):
                raise Unknown('Повреждён журнал стенда. Файл не изменён; нужна ручная проверка.')
            records=result.get('history',[])+([result['current']] if 'current' in result else [])
            if any(not isinstance(item,dict) or not isinstance(item.get('id'),str) or not isinstance(item.get('state'),str) or not isinstance(item.get('events',[]),list) for item in records) or any(not isinstance(value,dict) for value in result.get('owned',{}).values()) or ('pending' in result and not isinstance(result['pending'],(dict,str))):
                raise Unknown('Повреждены записи журнала стенда. Файл не изменён; нужна ручная проверка.')
            return result
        if path.exists() and (path.stat().st_nlink!=1 or path.stat().st_size>2*1024*1024):raise Unknown('Недопустимый журнал стенда.')
        path.parent.mkdir(parents=True,exist_ok=True)
        temporary=None
        try:
            with tempfile.NamedTemporaryFile(dir=path.parent,delete=False,mode='w',encoding='utf-8') as stream:
                temporary=Path(stream.name);json.dump(value,stream,ensure_ascii=False);stream.flush();os.fsync(stream.fileno())
            replace_file(temporary,path,self.store.safe)
        finally:
            if temporary and temporary.exists():temporary.unlink()
    def _cleanup(self):
        for key,value in list(self.exports.items()):
            if value['expires']<time.monotonic():del self.exports[key]
        for key,value in list(self.plans.items()):
            if value['expires']<time.monotonic() and not value.get('used'):
                for handle in value['leases'].values():handle.close()
                del self.plans[key]
        terminal=[key for key,job in self.jobs.items() if job['state'] not in ('queued','running')]
        for key in terminal[:-20]:
            self.jobs.pop(key,None);self.plans.pop(key,None)
    @staticmethod
    def _vlan_port(manager,record,index):
        port=manager.status(record)['ports'][index]
        if (port.get('index')!=index or port.get('connected') is not True or port.get('authorized') is not True
                or type(port.get('access_vlan')) is not int or type(port.get('vlan_epoch')) is not int):
            raise Conflict('Нужен подключённый Access-порт с подтверждённым владельцем.')
        return port

    @staticmethod
    def _vlan_group(row,network):
        try:return next(group for group in row.get('switches',[]) if group['id']==network and 'segments' in group)
        except StopIteration:raise Conflict('Управляемый коммутатор не найден.') from None

    def _vlan_target(self,row,network,index,target):
        candidate=deepcopy(row);group=self._vlan_group(candidate,network)
        if not 0<=index<len(group['members']) or group['members'][index].get('mode')!='access':
            raise Conflict('Выбранный порт не работает в режиме Access.')
        segment=next((s for s in group['segments'] if s['id']==target),None)
        if segment is None:raise Conflict('Целевой сегмент VLAN не найден.')
        group['members'][index]['segments']=[target]
        return candidate,segment['vlan']

    def _finish_vlan_move(self,row,journal):
        intent=journal['vlan_move'];key=row['id'];current=fingerprint(row)
        if current not in (intent['before'],intent['after']):
            raise Conflict('Сохранённая топология изменилась во время переключения VLAN.')
        record=journal.get('switches',{}).get(intent['network'])
        if not record or record['run_id']!=intent['run_id']:
            raise Conflict('Коммутатор изменился. Требуется сверка VLAN.')
        port=self._vlan_port(self.host.switch_manager(),record,intent['index'])
        observed=(port['access_vlan'],port['vlan_epoch'])
        if observed==(intent['target_vlan'],intent['epoch']+1):
            if current==intent['before']:
                candidate,_=self._vlan_target(row,intent['network'],intent['index'],intent['target'])
                row=self.store.save(candidate,row['revision'])
            if fingerprint(row)!=intent['after']:
                raise Conflict('Сохранённое переключение VLAN требует сверки.')
            applied=True
        elif observed==(intent['old_vlan'],intent['epoch']) and current==intent['before']:
            applied=False
        else:
            raise Conflict('Фактическое назначение VLAN отличается от ожидаемого. Требуется сверка.')
        journal['topology']=fingerprint(row)
        journal.pop('vlan_move')
        self._journal(key,journal)
        return row,applied

    def move_vlan(self,key,revision,network,vm,nic,target):
        key=identifier(key);network=identifier(network);target=identifier(target)
        if type(revision) is not int or not isinstance(vm,str) or not isinstance(nic,str):
            raise ValueError('Некорректное переключение VLAN.')
        with vm_lock(self.root,'stand-execution-'+key):
            row=self.store.read(key);journal=self._journal(key)
            if journal.get('vlan_move'):
                row,_=self._finish_vlan_move(row,journal)
            if row['revision']!=revision:
                raise Conflict('Стенд изменился. Обнови рабочее окно сети.')
            if journal.get('pending') or (journal.get('current') or {}).get('state') in ('queued','running','interrupted'):
                raise Conflict('Сначала завершите операцию со стендом и обновите его состояние.')
            group=self._vlan_group(row,network)
            index=next((i for i,end in enumerate(group['members']) if (end['vm'],end['nic'])==(vm,nic)),None)
            if index is None:raise Conflict('Адаптер отсутствует в коммутаторе.')
            candidate,target_vlan=self._vlan_target(row,network,index,target)
            record=journal.get('switches',{}).get(network)
            if not record or journal.get('topology')!=fingerprint(row):
                raise Conflict('Активная топология стенда не подтверждена.')
            owner=journal.get('owned',{}).get(vm,{});identity=owner.get('identity')
            config=self.host.config(vm)
            if not identity or self.host.identity(vm,config)!=identity or self.host.config_hash(vm)!=owner.get('config_hash'):
                raise Conflict('Запущенный адаптер или его конфигурация не подтверждены.')
            manager=self.host.switch_manager()
            port=self._vlan_port(manager,record,index)
            saved=group['members'][index]['segments'][0]
            old_vlan=next(s['vlan'] for s in group['segments'] if s['id']==saved)
            if port['access_vlan']!=old_vlan:
                raise Conflict('Фактическое назначение VLAN отличается от сохранённого.')
            if saved==target:return row
            after=dict(candidate,revision=revision+1)
            journal['vlan_move']=dict(network=network,index=index,target=target,run_id=record['run_id'],
                                      target_vlan=target_vlan,old_vlan=old_vlan,epoch=port['vlan_epoch'],
                                      before=fingerprint(row),after=fingerprint(after))
            self._journal(key,journal)
            try:
                for _ in range(3):
                    if manager.move_access(record,index,port['vlan_epoch'],old_vlan,target_vlan,identity)!='busy':break
                    time.sleep(.05)
            except (OSError,ValueError):
                # The command may have completed before its reply was lost.
                result,applied=self._finish_vlan_move(row,journal)
                if applied:return result
                raise
            result,applied=self._finish_vlan_move(row,journal)
            if not applied:raise Conflict('Коммутатор занят передачей. Повтори переключение.')
            return result

    def make_plan(self,key,action='start',include_existing=False,force=False):
        if action not in ('start','stop') or type(include_existing) is not bool or type(force) is not bool:raise ValueError('Некорректное действие стенда.')
        with self.guard,(self.host.planning() if hasattr(self.host,'planning') else nullcontext()):
            self._cleanup()
            if self.closed:raise Conflict('Сервис закрывается.')
            if len(self.plans)>=32:raise Conflict('Слишком много планов. Дождись истечения старых планов.')
            row=upgrade(self.store.read(identifier(key)));journal=self._journal(key)
            if journal.get('vlan_move'):raise Conflict('Сначала обновите состояние VLAN, чтобы сверить незавершённое переключение.')
            configs={n:self.host.config(n) for n in row['members']};hashes={n:self.host.config_hash(n) for n in configs}
            identities={n:self.host.identity(n,data) for n,data in configs.items()}
            pending=journal.get('pending')
            if pending:
                if isinstance(pending,dict) and pending.get('identity'):
                    n=pending['name'];identity=pending['identity']
                    if n in identities and identities[n]==identity and journal.get('topology')==fingerprint(row) and pending.get('hash')==hashes[n]:
                        journal.setdefault('owned',{})[n]=dict(identity=identity,config_hash=hashes[n]);journal.pop('pending');self._journal(key,journal)
                    elif not self.host.alive(identity):journal.pop('pending');self._journal(key,journal)
                    else:raise Unknown('Предыдущий запуск не подтверждён через QMP: '+n)
                else:raise Unknown('Предыдущий запуск не подтверждён. Проверь журнал и процессы, повтор заблокирован.')
            ports={};leases={};owned=journal.get('owned',{})
            try:
                used=self.host.ports()
                if action=='start' and hasattr(self.host,'validate_ports'):self.host.validate_ports(configs)
                for link in row['links']:
                    names=[link[r]['vm'] for r in ('listen','connect')]
                    active=[n for n in names if identities[n]]
                    if active:
                        if journal.get('topology')!=fingerprint(row):raise Conflict('Работающая VM использует другую топологию. Сначала выключи её.')
                        for n in active:
                            if owned.get(n,{}).get('identity')!=identities[n]:raise Conflict('Работающая VM не принадлежит этой сети: '+n)
                            if owned[n].get('config_hash')!=hashes[n]:raise Conflict('Файл параметров работающей VM изменился: '+n)
                        port=journal.get('ports',{}).get(link['id'])
                        if not port:raise Unknown('Неизвестен порт работающей связи.')
                    else:
                        handle=reserve()
                        while handle.getsockname()[1] in used:
                            handle.close();handle=reserve()
                        port=handle.getsockname()[1];leases[link['id']]=handle
                    used.add(port);ports[link['id']]=port
                for group in row.get('multicast',[]):
                    for end in group['members']:
                        name=end['vm']
                        if identities[name]:
                            if journal.get('topology')!=fingerprint(row) or owned.get(name,{}).get('identity')!=identities[name] or owned[name].get('config_hash')!=hashes[name]:
                                raise Conflict('Работающая VM не принадлежит этой multicast-сети: '+name)
                for group in row.get('switches',[]):
                    names=[end['vm'] for end in group['members']];record=journal.get('switches',{}).get(group['id'])
                    if action=='start':self.host.switch_manager().verify()
                    if any(identities[n] for n in names):
                        if journal.get('topology')!=fingerprint(row) or not record:raise Conflict('Неизвестная сеть работающих участников.')
                        for n in names:
                            if identities[n] and (owned.get(n,{}).get('identity')!=identities[n] or owned[n].get('config_hash')!=hashes[n]):raise Conflict('Работающая VM принадлежит другой сети: '+n)
                        if action=='start':self.host.switch_manager().status(record)
                    if record:
                        if record.get('pending') or type(record.get('pid')) is not int:raise Unknown('Неподтверждённый запуск коммутатора. Требуется сверка процессов.')
                        live=self.host.switch_manager().check(record)
                        if live and journal.get('topology')!=fingerprint(row):raise Conflict('Сначала останови прежнюю сеть стенда.')
                    else:live=False
                    for index in range(len(group['members'])):
                        port_key=switch_port(group,index)
                        if live or (record and action=='stop'):port=record['ports'][index]
                        else:
                            handle=reserve()
                            while handle.getsockname()[1] in used:handle.close();handle=reserve()
                            port=handle.getsockname()[1];leases[port_key]=handle
                        ports[port_key]=port;used.add(port)
                topology=topology_plan(row,configs,ports)
                if action=='start':
                    if hasattr(self.host,'multicast_preflight'):self.host.multicast_preflight(topology['configs'])
                    for name,data in configs.items():self.host.preflight(name,data,identities[name] is not None)
                    # Two stopped members must not own the same writable image.
                    from vm_storage import media
                    disks={}
                    for name,data in configs.items():
                        for path,kind in media(data):
                            if kind=='iso':continue
                            disk=str(path.resolve()).casefold()
                            if disk in disks:raise Conflict('Общий записываемый диск: '+disks[disk]+' и '+name)
                            disks[disk]=name
                selected=[n for n in reversed(row['order']) if identities[n] and (include_existing or owned.get(n,{}).get('identity')==identities[n])]
                value=dict(id=uuid.uuid4().hex,key=key,action=action,force=force,row=row,hashes=hashes,
                           identities=identities,ports=ports,configs=topology['configs'],leases=leases,
                           selected=selected,expires=time.monotonic()+120,used=False)
                public=dict(id=value['id'],stand_id=key,action=action,force=force,include_existing=include_existing,
                    order=row['order'] if action=='start' else selected,
                    already_running=[n for n in row['order'] if identities[n]],
                    networks=topology['networks'],switches=deepcopy(row.get('switches',[])),ports=ports,resources=self.host.capacity(),
                    requested_ram_mb=sum(d.get('ram_mb',0) for n,d in configs.items() if not identities[n]),
                    requested_cores=sum(d.get('cores',0) for n,d in configs.items() if not identities[n]),
                    warning=topology['warning']+' Ресурсы — оценка, а не гарантия производительности. Отмена оставит запущенные VM работать.')
                value['public']=public;self.plans[value['id']]=value
                if public['resources'].get('available_ram_mb') is not None and public['requested_ram_mb']>public['resources']['available_ram_mb']:
                    public['warning']+=' Запрошенная RAM превышает доступную физическую память; возможны ошибки запуска и замедление.'
                if public['resources'].get('host_cores') and public['requested_cores']+public['resources']['running_cores']>public['resources']['host_cores']:
                    public['warning']+=' Сумма vCPU превышает число логических процессоров хоста; возможна конкуренция за CPU.'
                return deepcopy(public)
            except BaseException:
                for handle in leases.values():handle.close()
                raise
    def execute(self,plan_id,confirmation):
        with self.guard:
            if self.closed:raise Conflict('Сервис закрывается.')
            self._cleanup();value=self.plans.get(identifier(plan_id))
            if value is None:raise Conflict('План истёк. Проверь стенд заново.')
            if confirmation!=plan_id:raise ValueError('Нужно подтвердить конкретный план.')
            if plan_id in self.jobs:return self.status(plan_id)
            if any(j['state'] in ('queued','running') and set(j['members'])&set(value['row']['members']) for j in self.jobs.values()):raise Conflict('Участник занят другой операцией стенда.')
            job=dict(id=plan_id,stand_id=value['key'],members=value['row']['members'],state='queued',phase='Ожидание',current=None,steps={},events=[],error=None,category=None,cancel=threading.Event())
            marker=self.root/'stand-runtime'/'active'/(plan_id+'.lock');self.store.safe(marker);marker.parent.mkdir(parents=True,exist_ok=True)
            lease=marker.open('x+b');lease.write(b'1');lease.flush();job['_lease']=(lease,marker)
            self.jobs[plan_id]=job;value['used']=True
            thread=threading.Thread(target=self._run,args=(value,job),daemon=True,name='stand-'+plan_id);job['thread']=thread
            try:thread.start()
            except BaseException:
                lease.close();marker.unlink(missing_ok=True);self.jobs.pop(plan_id,None);value['used']=False;raise
            return self.status(plan_id)
    def discard(self,plan_id):
        with self.guard:
            value=self.plans.get(identifier(plan_id))
            if value and value['used']:raise Conflict('Операция уже начата; используй отмену будущих этапов.')
            if value:
                for handle in value['leases'].values():handle.close()
                del self.plans[plan_id]
            return dict(discarded=True)
    def _event(self,job,phase,name=None):
        with self.guard:
            job['phase']=phase;job['current']=name
            job['events'].append(dict(time=time.time(),phase=phase,vm=name));job['events']=job['events'][-500:]
            self._record(job)
    def _record(self,job):
        journal=job.get('_journal')
        if journal is None:return
        summary=deepcopy({k:v for k,v in job.items() if k not in ('thread','cancel','_journal','_lease')})
        summary['events']=summary['events'][-100:];journal['current']=summary
        if job['state'] not in ('queued','running'):
            history=[item for item in journal.get('history',[]) if item.get('id')!=job['id']]
            history.append(summary);journal['history']=history[-20:]
        self._journal(job['stand_id'],journal)
    def _check_cancel(self,job):
        if self.closed or job['cancel'].is_set():raise Cancelled()
    def _wait(self,job,test,timeout,label):
        deadline=time.monotonic()+timeout
        while True:
            self._check_cancel(job)
            if test():return
            if time.monotonic()>=deadline:raise TimeoutError(label)
            job['cancel'].wait(.1)
    def _run(self,value,job):
        row=value['row'];key=value['key'];journal=None
        try:
            with ExitStack() as locks:
                try:
                    locks.enter_context(vm_lock(self.root,'stand-execution-'+key))
                    for name in sorted(row['members']):locks.enter_context(self.host.lock(name))
                except ValueError as error:raise Conflict(str(error)) from error
                with self.guard:job['state']='running'
                if upgrade(self.store.read(key))!=row:raise Conflict('Определение стенда изменилось после проверки.')
                for name in row['members']:
                    if self.host.config_hash(name)!=value['hashes'][name]:raise Conflict('Параметры VM изменились: '+name)
                    if self.host.identity(name,self.host.config(name))!=value['identities'][name]:raise Conflict('Состояние VM изменилось: '+name)
                journal=self._journal(key)
                if journal.get('vlan_move'):raise Unknown('Состояние переключения VLAN требует сверки.')
                if journal.get('pending'):raise Unknown('В журнале есть неподтверждённый запуск '+str(journal['pending'])+'. Сверь процессы перед повтором.')
                journal.update(topology=fingerprint(row),ports=value['ports']);journal.setdefault('owned',{})
                job['_journal']=journal;self._record(job)
                sequence=row['order'] if value['action']=='start' else value['selected']
                confirmed={n:i for n,i in value['identities'].items() if i}
                if value['action']=='start':
                    for group in row.get('switches',[]):
                        self._check_cancel(job);manager=self.host.switch_manager();record=journal.setdefault('switches',{}).get(group['id'])
                        if record and manager.check(record):manager.status(record)
                        else:
                            if any(confirmed.get(end['vm']) for end in group['members']):raise Unknown('Коммутатор потерян при работающих гостях. Выключи их перед восстановлением.')
                            self._event(job,'Запуск общей сети '+group['name'])
                            for index in range(len(group['members'])):
                                handle=value['leases'].pop(switch_port(group,index),None)
                                if handle:handle.close()
                            def persist(record):
                                if record is None:journal['switches'].pop(group['id'],None)
                                else:journal['switches'][group['id']]=record
                                self._journal(key,journal)
                            socket_ports=[value['ports'][switch_port(group,i)] for i in range(len(group['members']))]
                            vlan_ports=switch_vlan_ports(group)
                            if vlan_ports is None:
                                record=manager.start(group['id'],socket_ports,persist)
                            else:
                                record=manager.start(group['id'],socket_ports,persist,vlan_ports=vlan_ports,vlan_segments=[s['vlan'] for s in group['segments']])
                        for index,end in enumerate(group['members']):
                            if end['vm'] in confirmed:manager.authorize(record,index,confirmed[end['vm']])
                for name in sequence:
                    self._check_cancel(job);data=value['configs'][name];step=row['startup'][name]
                    for previous,identity in confirmed.items():
                        if not self.host.alive(identity):raise Unknown('Участник завершился между этапами: '+previous)
                    if value['action']=='stop':
                        identity=value['identities'][name]
                        if self.host.identity(name,self.host.config(name))!=identity:raise Conflict('Процесс изменился перед выключением: '+name)
                        self._event(job,'Принудительная остановка' if value['force'] else 'Штатное выключение',name)
                        job['steps'][name]='stopping';self.host.stop(name,value['force'])
                        self._wait(job,lambda:not self.host.alive(identity),step['timeout'],'VM не завершилась: '+name)
                        confirmed.pop(name,None);journal['owned'].pop(name,None);self._journal(key,journal);job['steps'][name]='stopped';continue
                    if name in confirmed:
                        self._connections(value,job,name,confirmed,step['timeout'])
                        self._switch_connections(row,journal,job,name,step['timeout']);job['steps'][name]='already-running';continue
                    self._event(job,'Задержка перед запуском (не готовность ОС)',name)
                    if job['cancel'].wait(step['delay']):raise Cancelled()
                    self._check_cancel(job)
                    for link in row['links']:
                        if link['connect']['vm']==name:
                            listener=link['listen']['vm'];identity=confirmed.get(listener)
                            if identity is None:raise Conflict('Слушатель ещё не готов: '+listener)
                            self._event(job,'Ожидание слушателя '+listener,name)
                            self._wait(job,lambda:self.host.listener(value['ports'][link['id']],identity),step['timeout'],'Слушатель недоступен: '+listener)
                    for link in row['links']:
                        if link['listen']['vm']==name:
                            handle=value['leases'].pop(link['id'],None)
                            if handle:handle.close()
                    self._event(job,'Создание процесса',name);job['steps'][name]='starting'
                    journal['pending']=dict(name=name,hash=value['hashes'][name]);self._journal(key,journal)
                    try:result=self.host.start(name,data,value['hashes'][name])
                    except Exception:
                        # Clear intent only after proving that no guest was created.
                        try:self.host.assert_stopped(name)
                        except Exception:pass
                        else:journal.pop('pending',None);self._journal(key,journal)
                        raise
                    if result.get('attached'):raise Conflict('VM уже запущена другим действием: '+name)
                    if result.get('identity'):journal['pending']['identity']=result['identity'];self._journal(key,journal)
                    if result.get('identity'):
                        for group in row.get('switches',[]):
                            for index,end in enumerate(group['members']):
                                if end['vm']==name:self.host.switch_manager().authorize(journal['switches'][group['id']],index,result['identity'])
                    self._event(job,'Процесс создан; проверка QMP',name);job['steps'][name]='process-created'
                    observed={}
                    def ready():
                        try:identity=self.host.identity(name,data)
                        except (Unknown,ValueError,OSError):
                            if result.get('identity') and not self.host.alive(result['identity']):raise Unknown('Процесс завершился до QMP: '+name)
                            return False
                        if identity:
                            if identity['pid']!=result['pid'] or (result.get('identity') and identity!=result['identity']):raise Unknown('QMP принадлежит другому процессу: '+name)
                            observed.update(identity);return True
                        return False
                    # Identity is required even for process readiness; a PID alone is insufficient.
                    self._wait(job,ready,step['timeout'],'QMP не готов: '+name)
                    confirmed[name]=dict(observed)
                    journal['owned'][name]=dict(identity=dict(observed),config_hash=value['hashes'][name]);journal.pop('pending',None);self._journal(key,journal)
                    job['steps'][name]='qmp-ready'
                    self._connections(value,job,name,confirmed,step['timeout'])
                    self._switch_connections(row,journal,job,name,step['timeout'])
                    if step['ready']=='tcp':
                        self._event(job,'Ожидание TCP-сервиса (не всей ОС)',name)
                        def tcp():
                            if not self.host.alive(observed):raise Unknown('VM завершилась: '+name)
                            try:
                                with socket.create_connection(('127.0.0.1',step['tcp_port']),timeout=.3):return True
                            except OSError:return False
                        self._wait(job,tcp,step['timeout'],'TCP-сервис не ответил: '+name);job['steps'][name]='tcp-ready'
                if value['action']=='stop':
                    for group in row.get('switches',[]):
                        if all(not self.host.identity(end['vm'],self.host.config(end['vm'])) for end in group['members']):
                            record=journal.get('switches',{}).get(group['id'])
                            if record:self.host.switch_manager().stop(record);journal['switches'].pop(group['id']);self._journal(key,journal)
                self._event(job,'Операция завершена; готовность ОС не измеряется')
                with self.guard:job['state']='completed'
        except Cancelled:
            with self.guard:job.update(state='cancelled',category='cancelled',error='Будущие этапы отменены. Уже запущенные VM оставлены работать.')
        except Exception as error:
            category=getattr(error,'category',None) or ('timeout' if isinstance(error,TimeoutError) else 'conflict' if isinstance(error,Conflict) else 'unknown' if isinstance(error,Unknown) else 'vm-error')
            with self.guard:job.update(state='failed',category=category,error=str(error)+'; проверь участника и сформируй новый план. Работающие VM не выключены.')
        finally:
            if journal and job['state'] in ('failed','cancelled'):
                for group in row.get('switches',[]):
                    try:
                        record=journal.get('switches',{}).get(group['id'])
                        if record and not record.get('pending') and all(self.host.identity(end['vm'],self.host.config(end['vm'])) is None for end in group['members']):
                            self.host.switch_manager().stop(record);journal['switches'].pop(group['id']);self._journal(key,journal)
                    except (OSError,ValueError):pass  # Unknown ownership always leaves the network intact.
            try:
                with self.guard:self._record(job)
            except (OSError,ValueError) as error:
                with self.guard:job.update(state='failed',category='unknown',error='Не удалось сохранить журнал. Выполни сверку: '+str(error))
            for handle in value['leases'].values():handle.close()
            value['leases'].clear()
            lease=job.get('_lease')
            if lease:
                lease[0].close()
                try:lease[1].unlink(missing_ok=True)
                except OSError:pass  # Unlocked stale marker is safe for the updater.
    def _switch_connections(self,row,journal,job,name,timeout):
        for group in row.get('switches',[]):
            for index,end in enumerate(group['members']):
                if end['vm']==name:
                    self._event(job,'Ожидание подключения к общей сети',name)
                    self._wait(job,lambda:self.host.switch_manager().status(journal['switches'][group['id']])['ports'][index]['connected'],timeout,'Участник не подключился к общей сети: '+name)
    def _connections(self,value,job,name,confirmed,timeout):
        for link in value['row']['links']:
            if link['connect']['vm']!=name:continue
            listener=confirmed.get(link['listen']['vm']);connector=confirmed.get(name)
            if not listener or not connector:raise Unknown('Не подтверждены участники сети: '+name)
            self._event(job,'Проверка установленного соединения QEMU (не IP гостя)',name)
            def ready():
                if not self.host.alive(listener) or not self.host.alive(connector):raise Unknown('Участник сетевого соединения завершился: '+name)
                return self.host.connected(value['ports'][link['id']],listener,connector)
            self._wait(job,ready,timeout,'Соединение QEMU не установлено: '+name)
            job['steps'][name]='network-ready'
    def status(self,operation):
        with self.guard:
            job=self.jobs.get(identifier(operation))
            if job is None:
                folder=self.root/'stand-runtime';self.store.safe(folder)
                invalid=0
                for path in sorted(folder.glob('*.json')):
                    try:journal=self._journal(path.stem)
                    except (OSError,ValueError):invalid+=1;continue
                    for saved in [journal.get('current',{})]+journal.get('history',[]):
                        if not isinstance(saved,dict):continue
                        if saved.get('id')==operation:
                            result=deepcopy(saved)
                            if result['state'] in ('queued','running'):result.update(state='interrupted',category='recovery-required',error='Операция прервана закрытием менеджера. Выполни сверку стенда; автоматического повторного запуска нет.')
                            return result
                raise ValueError('Операция не найдена. Повреждённых журналов: '+str(invalid))
            return deepcopy({k:v for k,v in job.items() if k not in ('thread','cancel','_journal','_lease')})
    def cancel(self,operation):
        with self.guard:
            job=self.jobs.get(identifier(operation))
            if job is None:raise ValueError('Операция не найдена.')
            job['cancel'].set();return self.status(operation)
    def overview(self,key):
        from vm_stand_diagnostics import summarize
        row=self.store.read(identifier(key));states={};configs={}
        if self._journal(key).get('vlan_move'):
            with vm_lock(self.root,'stand-execution-'+key):
                row=self.store.read(key);journal=self._journal(key)
                if journal.get('vlan_move'):row,_=self._finish_vlan_move(row,journal)
        for name in row['members']:
            try:
                configs[name]=self.host.config(name)
                states[name]='running' if self.host.identity(name,configs[name]) else 'stopped'
            except (Unknown,OSError,ValueError):states[name]='unknown'
        with self.guard:
            jobs=[j for j in self.jobs.values() if j['stand_id']==key]
            latest=jobs[-1] if jobs else None
            journal=self._journal(key);recovered=journal.get('current') if not latest else None
            count=sum(s=='running' for s in states.values())
            state='running' if count==len(states) else 'partial' if count else 'stopped'
            if any(s=='unknown' for s in states.values()):state='unknown'
            if latest and latest['state'] in ('queued','running'):state='starting' if self.plans[latest['id']]['action']=='start' else 'stopping'
            elif latest and latest['state']=='failed':state='error'
            elif recovered and recovered.get('state') in ('queued','running','interrupted'):state='unknown'
            operation=latest['id'] if latest else recovered.get('id') if recovered else None
            failed=latest or recovered or {}
            failure={k:failed.get(k) for k in ('state','category','error')}
        # Named-pipe deadlines must not hold the global job/cancellation lock.
        networks={}
        for group in row.get('switches',[]):
            record=journal.get('switches',{}).get(group['id'])
            if not record:
                networks[group['id']]=dict(state='stopped',guest_connectivity='not-tested')
                if failure['state']=='failed' and failure['category'] in ('helper-start','helper-unavailable','port-unavailable','permission','identity','protocol','connection'):
                    networks[group['id']].update(category=failure['category'],error=failure['error'] or '')
            else:
                try:
                    status=self.host.switch_manager().status(record)
                    networks[group['id']]=dict(state='connected' if all(p['connected'] for p in status['ports']) else 'helper-ready',status=status,guest_connectivity='not-tested')
                except (ValueError,OSError) as error:
                    networks[group['id']]=dict(state='unknown',category=getattr(error,'category','helper-unavailable'),error=str(error),guest_connectivity='not-tested')
                    if count:state='error'
                    elif state!='error':state='unknown'
        return dict(state=state,members=states,networks=networks,network_diagnostics=summarize(row,configs,states,networks),operation_id=operation,revision=row['revision'])
    def activity(self):
        with self.guard:
            result={}
            for job in self.jobs.values():
                state='error' if job['state']=='failed' else ('starting' if self.plans[job['id']]['action']=='start' else 'stopping') if job['state'] in ('queued','running') else ''
                result[job['stand_id']]=dict(state=state,phase=job['phase'],current=job['current'],operation_id=job['id'])
            return result
    def close(self):
        with self.guard:
            self.closed=True
            for job in self.jobs.values():job['cancel'].set()
            for value in self.plans.values():
                if not value.get('used'):
                    for handle in value['leases'].values():handle.close()

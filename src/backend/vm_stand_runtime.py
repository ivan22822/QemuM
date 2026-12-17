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
from vm_stand_ipv4 import switch_dhcp_config
from vm_runtime import vm_lock, watch_qmp_process
import vm_nic_hotplug as nic_hotplug
import vm_network_plan as network_plan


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
    def start(self,name,data,expected,*,prepare_nic=False):
        from vm_runtime import ProcessWatcher
        result=self.service.start({'name':name},stand_data=data,expected_hash=expected,prepare_nic=prepare_nic)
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
                temporary=Path(stream.name);json.dump(value,stream,ensure_ascii=False);stream.flush()
                if stream.tell()>2*1024*1024:raise Unknown('Лимит журнала стенда. Прежняя запись сохранена.')
                os.fsync(stream.fileno())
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

    def _finish_access_save(self,row,journal):
        saved=journal['access_save']
        if fingerprint(row)==saved['before']:
            candidate,_=self._vlan_target(row,saved['network'],saved['index'],saved['target'])
            row=self.store.save(candidate,row['revision'])
        if fingerprint(row)!=saved['after']:raise Conflict('Сохранённая схема VLAN изменилась.')
        journal['topology']=saved['after']
        journal.pop('access_save')
        self._journal(row['id'],journal)
        return row

    def _nic_observe(self,journal,record):
        req=record['request']
        name=req['vm_id']
        config=self.host.config(name)
        switch=journal.get('switches',{}).get(req['network_id'])
        if not switch or switch['run_id']!=req['run_id']:
            return 'unknown'
        manager=self.host.switch_manager()
        def port():
            return manager.status(switch)['ports'][req['port_id']]
        if self.host.identity(name,config)!=record['identity']:
            return 'unknown'
        before=port()
        claim=req['operation_id'] if req['action']=='add' else journal.get('nic_attached',{}).get(nic_hotplug.active_key(req),{}).get('claim')
        def query(command,args=None):
            return self.host.service.query(name,config,command,args,timeout=2)
        outcome=nic_hotplug.inspect_card(req,query,before,claim)
        after=port()
        if (self.host.identity(name,config)!=record['identity'] or
                any(before.get(k)!=after.get(k) for k in ('claim','connected','authorized','port'))):
            return 'unknown'
        return outcome

    def _nic_reconcile(self,key,row,journal):
        # Caller holds the stand and member mutexes. Never reissue a QMP mutation.
        if not journal.get('nic_operations'):
            return
        nic_hotplug.archive(self,key,journal)
        op=journal.get('nic_pending')
        if op is None:
            return
        item=journal['nic_operations'][op]
        req=item['request']
        nic_hotplug.validate(req)
        owner=journal.get('owned',{}).get(req['vm_id'])
        if (req['stand_id']!=key or req['operation_id']!=op or req['vm_id'] not in row['members']
                or not owner or owner['identity']!=item['identity']
                or owner['config_hash']!=self.host.config_hash(req['vm_id'])
                or journal.get('topology')!=fingerprint(row)):
            raise Conflict('Не подтверждён исходный запуск адаптера.')
        nic_hotplug.execute(journal,req,None,item['identity'],lambda s:self._journal(key,s),
                            None,lambda old:self._nic_observe(journal,old))
        nic_hotplug.guard(journal)

    def _nic_operation(self,request,*,prepare,drive,observe=None,repair=None,boot=None):
        """Internal 5B boundary. Callbacks are trusted backend code, never RPC input."""
        request=deepcopy(request)
        nic_hotplug.validate(request)
        key=request['stand_id']
        name=request['vm_id']
        with vm_lock(self.root,'stand-execution-'+key):
            row=upgrade(self.store.read(key))
            if self.closed or name not in row['members'] or row['revision']!=request['plan_revision']:
                raise Conflict('Обнови план стенда.')
            with self.host.lock(name):
                journal=self._journal(key) if boot is None else boot
                if (journal.get('pending') or journal.get('access_save') or journal.get('vlan_move') or
                        (journal.get('hot') or {}).get('intent') or
                        any(r.get('intent') for r in journal.get('routes',{}).values()) or
                        (boot is None and (journal.get('current') or {}).get('state') in ('queued','running','interrupted'))):
                    raise Conflict('Сначала заверши операцию стенда.')
                switch=journal.get('switches',{}).get(request['network_id'])
                group=next((g for g in row.get('switches',[]) if g['id']==request['network_id']),None)
                relay_slots={}
                if journal.get('hot'):
                    from vm_stand_hot import slots
                    relay_slots=slots(row,journal['hot']['endpoint'])
                if (not group or 'segments' in group or request['port_id']<len(group['members'])
                        or relay_slots.get(request['network_id'])==request['port_id']):
                    raise Conflict('Требуется отдельный подготовленный порт обычного коммутатора.')
                if (journal.get('topology')!=fingerprint(row) or not switch or
                        switch['run_id']!=request['run_id'] or request['port_id']>=len(switch['ports'])):
                    raise Conflict('Запуск или сеть стенда изменились.')
                owner=journal.get('owned',{}).get(name)
                identity=self.host.identity(name,self.host.config(name))
                if (not owner or not identity or identity!=owner['identity'] or
                        self.host.config_hash(name)!=owner['config_hash']):
                    raise Conflict('Принадлежность запущенной ВМ не подтверждена.')
                plan=None
                if repair is not None:
                    if journal.get('nic_pending')!=request['operation_id']:
                        raise Conflict('Нет такой ожидающей операции.')
                    observe=lambda old:repair(journal,old)
                if request['operation_id'] not in journal.get('nic_operations',{}):
                    if repair is not None:raise Conflict('Запись операции не найдена.')
                    nic_hotplug.guard(journal)
                    nic_hotplug.vm_guard(self.root/'machines',name)
                    plan=prepare(deepcopy(row),deepcopy(journal))
                    nic_hotplug.register(self,key,name)
                if observe is None:
                    observe=lambda old:self._nic_observe(journal,old)
                def checked_drive(checkpoint):
                    def commit(state,reason='',*,relay=None):
                        if state in ('reserved','backend_ready','attached','removal_pending','detached'):
                            expected=request['operation_id']
                            if request['action']=='remove':
                                expected=journal['nic_attached'][nic_hotplug.active_key(request)]['claim']
                            port=self.host.switch_manager().status(switch)['ports'][request['port_id']]
                            if port.get('port')!=switch['ports'][request['port_id']]:
                                raise Conflict('Порт сети изменился.')
                            if state=='detached':
                                if port.get('connected') is not False or port.get('authorized') is not False or port.get('claim'):
                                    raise Conflict('Порт ещё занят.')
                            elif port.get('claim')!=expected or port.get('authorized') is not True:
                                raise Conflict('Резерв принадлежит другой операции.')
                            elif state=='attached' and port.get('connected') is not True:
                                raise Conflict('Нет подключения к порту.')
                        checkpoint(state,reason,relay=relay)
                    drive(commit)
                previous=journal.get('nic_operations',{}).get(request['operation_id'],{}).get('state')
                result=nic_hotplug.execute(journal,request,plan,identity,
                    lambda snapshot:self._journal(key,snapshot),checked_drive,observe)
                if previous!=result['state'] and isinstance(self.host,Host):
                    label={'attached':'подключена до выключения','detached':'удалена','refused':'удаление отклонено',
                           'rejected':'подключение отклонено'}.get(result['state'],'требуется сверка')
                    self.host.service.event(name,'Временная карта '+request['mac']+' · '+label)
                return result

    def move_vlan(self,key,revision,network,vm,nic,target):
        key=identifier(key);network=identifier(network);target=identifier(target)
        if type(revision) is not int or not isinstance(vm,str) or not isinstance(nic,str):
            raise ValueError('Некорректное переключение VLAN.')
        with vm_lock(self.root,'stand-execution-'+key):
            row=self.store.read(key);journal=self._journal(key)
            nic_hotplug.guard(journal)
            if journal.get('vlan_move'):
                row,_=self._finish_vlan_move(row,journal)
            if row['revision']!=revision:
                raise Conflict('Стенд изменился. Обнови рабочее окно сети.')
            if journal.get('access_save') or journal.get('pending') or (journal.get('current') or {}).get('state') in ('queued','running','interrupted'):
                raise Conflict('Сначала завершите операцию со стендом и обновите его состояние.')
            group=self._vlan_group(row,network)
            index=next((i for i,end in enumerate(group['members']) if (end['vm'],end['nic'])==(vm,nic)),None)
            if index is None:raise Conflict('Адаптер отсутствует в коммутаторе.')
            route=journal.get('routes',{}).get(vm+'/'+nic)
            if route:
                if target not in route['targets']:raise Conflict('Нет свободного порта VLAN.')
                from vm_stand_hot import HotSession
                candidate,_=self._vlan_target(row,network,index,target)
                session=HotSession(self,row,journal,route)
                with self.host.lock(vm):
                    identity=self.host.identity(vm,self.host.config(vm))
                    if (not identity or route.get('guest')!=identity or journal.get('topology')!=fingerprint(row)
                        or self.host.config_hash(vm)!=journal['owned'][vm]['config_hash']):
                        raise Conflict('Сначала сверь карту.')
                    if route.get('intent') or route.get('choice') not in [s['id'] for s in group['segments']]:
                        raise Conflict('Открой текущий маршрут в дашборде.')
                    state=session.reconcile()
                    session.move(target,state)
                    journal.setdefault('saved_routes',{})[vm+'/'+nic]=dict(choice=target,mac=route['mac'],
                        cable=network_plan.preferences(journal,route).get('cable',True))
                    journal['access_save']=dict(network=network,index=index,target=target,
                        before=fingerprint(row),after=fingerprint(dict(candidate,revision=revision+1)))
                    self._journal(key,journal)
                    row=self._finish_access_save(row,journal)
                return row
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

    def hot_network(self,args,*,observe=False):
        from vm_stand_hot import HotSession,selection
        key=identifier(args.get('id'))
        with vm_lock(self.root,'stand-execution-'+key):
            row=upgrade(self.store.read(key))
            if row['revision']!=args.get('revision'):raise Conflict('Обнови стенд.')
            journal=self._journal(key)
            nic_hotplug.guard(journal)
            if journal.get('access_save') or journal.get('vlan_move') or journal.get('pending') or (journal.get('current') or {}).get('state') in ('queued','running'):
                raise Conflict('Сначала заверши операцию стенда.')
            choices=list(journal.get('routes',{}).values())
            endpoint=args.get('endpoint')
            hot=journal.get('hot')
            if choices:
                if not endpoint and len(choices)>1:
                    if any(k in args for k in ('target','up','save_only')):raise Conflict('Выбери карту.')
                    return dict(adapters=[r['endpoint'] for r in choices])
                hot=next((r for r in choices if not endpoint or r['endpoint']==endpoint),None)
            if not hot:
                configs={n:self.host.config(n) for n in row['members']}
                if not any(self.host.identity(n,data) for n,data in configs.items()) and 'target' not in args:
                    return dict(candidates=selection(row,configs))
                raise Conflict('Нет подготовки. Запусти стенд заново с совместимой картой и явным MAC.')
            if journal.get('topology')!=fingerprint(row) or (endpoint and hot['endpoint']!=endpoint):
                raise Conflict('Топология или адаптер изменились.')
            name=hot['endpoint']['vm']
            with self.host.lock(name):
                owner=journal.get('owned',{}).get(name,{})
                actual=self.host.identity(name,self.host.config(name))
                if (not actual or actual!=owner.get('identity') or hot.get('guest')!=actual
                        or self.host.config_hash(name)!=owner.get('config_hash')
                        or ('vm_epoch' in args and args['vm_epoch']!=nic_hotplug.epoch(actual))):
                    raise Conflict('Запущенный адаптер не подтверждён.')
                changes=any(k in args for k in ('target','up','save_only'))
                if changes:
                    from vm_live_nic import check_route
                    check_route(self.root,name,key,actual,hot['endpoint']['nic'],args.get('nic_revision'))
                if observe and changes:
                    raise Conflict('Запрос состояния не изменяет маршрут.')
                if hot.get('intent') and (observe or changes):
                    raise Conflict('Исход переключения неизвестен. Открой горячую сеть для сверки.')
                from vm_stand_hot import RelayOutcomeUnknown
                if isinstance(self.host,Host) and ('target' in args or 'up' in args or hot.get('intent')):
                    self.host.service.guest_addresses.pop((name,hot['mac'].lower()),None)
                try:
                    result=HotSession(self,row,journal,hot).apply(args)
                except RelayOutcomeUnknown as exc:
                    raise Unknown(str(exc)) from exc
                except (ValueError,OSError) as exc:
                    if hot.get('intent'):
                        raise Unknown('Исход переключения не подтверждён. Сначала сверь маршрут.') from exc
                    raise Conflict(str(exc)) from exc
                if isinstance(self.host,Host) and any(k in args for k in ('target','up','save_only')):
                    self.host.service.event(name,hot['mac']+' · '+result['label']+
                        (' · кабель отключён' if result['cable'] is False else ' · проверь IP в госте'))
                return result

    def make_plan(self,key,action='start',include_existing=False,force=False,hot=None,nic=None):
        if action not in ('start','stop') or type(include_existing) is not bool or type(force) is not bool:raise ValueError('Некорректное действие стенда.')
        with self.guard,(self.host.planning() if hasattr(self.host,'planning') else nullcontext()):
            self._cleanup()
            if self.closed:raise Conflict('Сервис закрывается.')
            if len(self.plans)>=32:raise Conflict('Слишком много планов. Дождись истечения старых планов.')
            row=upgrade(self.store.read(identifier(key)));journal=self._journal(key)
            if journal.get('access_save') or journal.get('vlan_move'):raise Conflict('Сначала обновите состояние VLAN, чтобы сверить незавершённое переключение.')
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
            from vm_stand_hot import slots,selection
            running=any(identities.values())
            if nic is not None:
                if running or action!='start' or hot is not None:
                    raise Conflict('Подготовка NIC требует отдельного холодного запуска стенда.')
                from vm_nic_add import preparation
                nic=preparation(nic,row,configs)
            elif running and action=='start' and journal.get('nic_slot'):
                nic=deepcopy(journal['nic_slot'])
                if hot or not identities.get(nic['vm']):
                    raise Conflict('Останови стенд перед повторной подготовкой NIC.')
            if hot is not None and (running or action!='start'):raise Conflict('Подготовка требует остановленного стенда.')
            if running and journal.get('hot') and action=='start':
                hot=journal['hot']['endpoint']
                if not identities.get(hot['vm']):raise Conflict('Сначала останови стенд для повторной подготовки.')
            auto=None
            if (action=='start' and hot is None and nic is None and (not running or journal.get('layout'))
                    and row.get('switches') and getattr(self.host.switch_manager(),'helper',None)):
                auto=network_plan.layout(row,configs)
                if running:
                    if journal.get('topology')!=fingerprint(row):raise Conflict('Изменилась схема портов.')
                    auto=deepcopy(journal['layout'])
                if not auto['routes'] and not auto['slots'] and not auto.get('spares'):auto=None
                if auto and not running:
                    for s in auto['slots']:
                        saved=journal.get('saved_slots',{}).get(network_plan.slot_key(s))
                        if saved and saved.get('network_id')!=s['network_id']:
                            raise Conflict('Назначение сохранённой карты изменилось. Восстанови сеть стенда.')
                if auto and len(json.dumps(auto,ensure_ascii=False).encode())>512*1024:
                    if journal.get('saved_routes') or journal.get('saved_slots'):
                        raise Conflict('Слишком много портов для сохранённой подготовки.')
                    auto=None
            extra={}
            if nic:extra[nic['network_id']]=nic['port_id']
            if hot is not None:
                extra=slots(row,hot)
                if not any((c['vm'],c['nic'])==(hot['vm'],hot['nic']) for c in selection(row,configs)):
                    raise Conflict('Нужна поддерживаемая карта с явным MAC.')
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
                    count=len(group['members'])
                    if extra.get(group['id'])==count:count+=1
                    if auto:count=auto['counts'][group['id']]
                    if action=='start' and live and len(record['ports'])!=count:raise Conflict('Останови прежнюю сеть перед подготовкой.')
                    for index in range(count):
                        port_key=switch_port(group,index)
                        if live or (record and action=='stop'):port=record['ports'][index]
                        else:
                            handle=reserve()
                            while handle.getsockname()[1] in used:handle.close();handle=reserve()
                            port=handle.getsockname()[1];leases[port_key]=handle
                        ports[port_key]=port;used.add(port)
                effective_ports=ports
                if hot is not None:
                    if running:relay_port=journal['hot']['relay']['port']
                    else:
                        leases['relay']=reserve()
                        relay_port=leases['relay'].getsockname()[1]
                    home=next(iter(extra))
                    effective_ports=dict(ports,**{home+'-'+str(extra[home]):relay_port})
                if auto:
                    effective_ports=dict(ports)
                    for key_id,route in auto['routes'].items():
                        name=route['endpoint']['vm']
                        home=route['targets'][route['home']]
                        if identities[name]:
                            relay_port=journal['routes'][key_id]['relay']['port']
                        else:
                            handle=reserve()
                            while handle.getsockname()[1] in used:handle.close();handle=reserve()
                            leases['relay/'+key_id]=handle
                            relay_port=handle.getsockname()[1]
                            used.add(relay_port)
                        effective_ports[home['network']+'-'+str(home['index'])]=relay_port
                        network_plan.initial(journal,route)
                topology=topology_plan(row,configs,effective_ports)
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
                if auto:
                    value['layout']=auto
                    value['preferences']=fingerprint([journal.get('saved_routes'),journal.get('saved_slots')])
                    public['prepared']=list(auto['routes'])
                    public['nic_slots']=deepcopy(auto['slots'])
                    public['warning']='Горячая сеть: '+', '.join(auto['routes'])+'. Управление адаптерами доступно в дашборде. Дополнительные порты прежнего режима: '+str(len(auto['slots']))+'. '+public['warning']
                    for key_id,route in auto['routes'].items():
                        if network_plan.initial(journal,route)[0]=='external':
                            public['warning']='Внешний NAT при старте: '+key_id+' (сохранён). '+public['warning']
                if hot is not None:
                    value['hot']=hot
                    public['warning']='Экспериментальная горячая сеть: '+hot['vm']+' / '+hot['nic']+'. Для нового IP обнови DHCP. '+public['warning']
                if nic:
                    value['nic_slot']=nic
                    public['nic_slot']=deepcopy(nic)
                    public['warning']='Только на этот запуск: '+nic['vm']+' — один свободный PCIe-порт rp1 и порт сети '+nic['network_name']+'. Карта добавляется отдельно. '+public['warning']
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
                nic_hotplug.archive(self,key,journal)
                nic_hotplug.guard(journal)
                if journal.get('access_save') or journal.get('vlan_move'):raise Unknown('Состояние переключения VLAN требует сверки.')
                if journal.get('pending'):raise Unknown('В журнале есть неподтверждённый запуск '+str(journal['pending'])+'. Сверь процессы перед повтором.')
                journal.update(topology=fingerprint(row),ports=value['ports']);journal.setdefault('owned',{})
                job['_journal']=journal;self._record(job)
                sequence=row['order'] if value['action']=='start' else value['selected']
                confirmed={n:i for n,i in value['identities'].items() if i}
                hot=value.get('hot')
                if value['action']=='start':
                    from vm_stand_hot import HotSession,slots
                    extra=slots(row,hot) if hot else {}
                    slot=value.get('nic_slot')
                    if slot:
                        extra[slot['network_id']]=slot['port_id']
                        journal['nic_slot']=deepcopy(slot)
                    elif not confirmed:
                        journal.pop('nic_slot',None)
                    if not confirmed:journal.pop('hot',None)
                    auto=value.get('layout')
                    if not confirmed:
                        for field in ('layout','routes','nic_slots'):journal.pop(field,None)
                    if auto:
                        if value['preferences']!=fingerprint([journal.get('saved_routes'),journal.get('saved_slots')]):
                            raise Conflict('Настройки запуска изменились. Обнови план.')
                        journal.update(layout=auto,nic_slots=auto['slots'])
                    for group in row.get('switches',[]):
                        self._check_cancel(job);manager=self.host.switch_manager();record=journal.setdefault('switches',{}).get(group['id'])
                        dhcp=switch_dhcp_config(key,group)
                        if record and manager.check(record):
                            status=manager.status(record)
                            expected=sorted(scope['vlan'] for scope in dhcp['scopes']) if dhcp else []
                            if status.get('dhcp_vlans',[])!=expected:
                                raise Conflict('Сначала останови стенд, чтобы применить настройки DHCPv4.')
                        else:
                            if any(confirmed.get(end['vm']) for end in group['members']):raise Unknown('Коммутатор потерян при работающих гостях. Выключи их перед восстановлением.')
                            self._event(job,'Запуск общей сети '+group['name'])
                            count=len(group['members'])
                            if extra.get(group['id'])==count:count+=1
                            if auto:count=auto['counts'][group['id']]
                            for index in range(count):
                                handle=value['leases'].pop(switch_port(group,index),None)
                                if handle:handle.close()
                            def persist(record):
                                if record is None:journal['switches'].pop(group['id'],None)
                                else:journal['switches'][group['id']]=record
                                self._journal(key,journal)
                            socket_ports=[value['ports'][switch_port(group,i)] for i in range(count)]
                            vlan_ports=switch_vlan_ports(group)
                            options={'dhcp':dhcp} if dhcp else {}
                            if vlan_ports is not None:
                                if auto:vlan_ports=';'.join([vlan_ports]+auto['policies'][group['id']])
                                options.update(vlan_ports=vlan_ports,vlan_segments=[s['vlan'] for s in group['segments']])
                            record=manager.start(group['id'],socket_ports,persist,**options)
                        for index,end in enumerate(group['members']):
                            if end!=hot and network_plan.address(end) not in journal.get('routes',{}) and end['vm'] in confirmed:manager.authorize(record,index,confirmed[end['vm']])
                failures=[]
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
                    network_plan.start_routes(self,row,journal,value,name)
                    if hot and hot['vm']==name:
                        lease=value['leases'].pop('relay')
                        port=lease.getsockname()[1];lease.close()
                        nic=next(n for n in data['network_adapters'] if n['id']==hot['nic'])
                        journal['hot']=dict(endpoint=hot,mac=nic['mac'])
                        session=HotSession(self,row,journal)
                        session.start(port)
                    self._event(job,'Создание процесса',name);job['steps'][name]='starting'
                    journal['pending']=dict(name=name,hash=value['hashes'][name]);self._journal(key,journal)
                    try:
                        options={'prepare_nic':True} if slot and slot['vm']==name else {}
                        prepared=sum(s['vm']==name for s in journal.get('nic_slots',[]))
                        if prepared:options['prepare_nic']=prepared
                        from vm_live_nic import boot_streams
                        streams=boot_streams(self,row,journal,name)
                        launch_data=dict(data,_scope=key,_streams=streams) if isinstance(self.host,Host) else data
                        result=self.host.start(name,launch_data,value['hashes'][name],**options)
                    except (ValueError,OSError) as exc:
                        # Only a proven non-start of an independent member permits continuing.
                        self.host.assert_stopped(name)
                        journal.pop('pending',None)
                        self._journal(key,journal)
                        shared=any(end['vm']==name for group in row.get('switches',[]) for end in group['members'])
                        if (hot or slot or any(link[side]['vm']==name for link in row['links']
                                              for side in ('listen','connect'))):raise
                        for adapter,route in list(journal.get('routes',{}).items()):
                            if route['endpoint']['vm']==name:
                                session=HotSession(self,row,journal,route)
                                session.control.stop(session.record)
                                del journal['routes'][adapter]
                                self._journal(key,journal)
                        # No guest was created. Release its relay before the shared switch.
                        if shared:raise
                        job['steps'][name]='failed'
                        failures.append(name+' · '+str(exc))
                        self._event(job,'Запуск отклонён',name)
                        continue
                    if result.get('attached'):raise Conflict('VM уже запущена другим действием: '+name)
                    if result.get('identity'):journal['pending']['identity']=result['identity'];self._journal(key,journal)
                    if result.get('identity'):
                        for group in row.get('switches',[]):
                            for index,end in enumerate(group['members']):
                                if end==hot and end['vm']==name:session.attach(result['identity'])
                                elif end['vm']==name and network_plan.address(end) in journal.get('routes',{}):
                                    route=journal['routes'][network_plan.address(end)]
                                    HotSession(self,row,journal,route).attach(result['identity'])
                                elif end['vm']==name:self.host.switch_manager().authorize(journal['switches'][group['id']],index,result['identity'])
                        for route in journal.get('routes',{}).values():
                            if route.get('extra') and route['endpoint']['vm']==name:
                                HotSession(self,row,journal,route).attach(result['identity'])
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
                    network_plan.restore_slots(self,row,journal,name)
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
                if failures:raise Conflict('Не запущены: '+' / '.join(failures))
                if value['action']=='stop':
                    for key_id,route in list(journal.get('routes',{}).items()):
                        if route['endpoint']['vm'] in confirmed:continue
                        from vm_stand_hot import HotSession
                        session=HotSession(self,row,journal,route)
                        if session.record and not session.record.get('pending'):
                            # No command is sent here. During teardown Windows can lose the
                            # executable path before the original process handle is signalled.
                            def ended():
                                from vm_switch import alive,SwitchError
                                try:return not session.control.check(session.record)
                                except SwitchError:return not alive(session.record)
                            self._wait(job,ended,8,'Помощник ещё работает.')
                        del journal['routes'][key_id]
                    if not confirmed:
                        journal.pop('layout',None)
                        journal.pop('nic_slots',None)
                    if not confirmed and journal.get('nic_slot',{}).get('vm') not in confirmed:
                        for item in journal.get('nic_operations',{}).values():
                            relay=item.get('relay')
                            if relay and not relay.get('pending') and item['state']=='attached':
                                from vm_hot_network import RelayControl
                                control=RelayControl(self.root,self.host.switch_manager().helper)
                                self._wait(job,lambda:not control.check(relay),8,'Помощник временной карты ещё работает.')
                        journal.pop('nic_slot',None)
                    if journal.get('hot') and journal['hot']['endpoint']['vm'] not in confirmed:
                        from vm_stand_hot import HotSession
                        session=HotSession(self,row,journal)
                        if session.record and not session.record.get('pending'):
                            self._wait(job,lambda:not session.control.check(session.record),8,'Помощник ещё завершает работу.')
                        journal.pop('hot',None)
                        self._journal(key,journal)
                    for group in row.get('switches',[]):
                        if not confirmed and all(not self.host.identity(end['vm'],self.host.config(end['vm'])) for end in group['members']):
                            record=journal.get('switches',{}).get(group['id'])
                            if record:self.host.switch_manager().stop(record);journal['switches'].pop(group['id']);self._journal(key,journal)
                if value['action']=='stop' and not confirmed:
                    nic_hotplug.archive(self,key,journal)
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
                        if record and not journal.get('routes') and not record.get('pending') and all(self.host.identity(end['vm'],self.host.config(end['vm'])) is None for end in group['members']):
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
                    route=journal.get('routes',{}).get(network_plan.address(end))
                    if route or journal.get('hot',{}).get('endpoint')==end:
                        from vm_stand_hot import HotSession
                        observed=HotSession(self,row,journal,route).reconcile()
                        if not observed.get('guest_connected') or not observed.get('connected'):
                            raise Conflict('Горячее подключение потеряно.')
                        continue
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
        if self._journal(key).get('access_save'):
            with vm_lock(self.root,'stand-execution-'+key):
                row=self.store.read(key);journal=self._journal(key)
                if journal.get('access_save'):row=self._finish_access_save(row,journal)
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
                    ports=status['ports']
                    spare=journal.get('nic_slot',{})
                    if journal.get('layout'):
                        required={i for i,e in enumerate(group['members']) if network_plan.address(e) not in journal.get('routes',{})}
                        for r in journal.get('routes',{}).values():
                            t=r['targets'].get(r.get('choice'))
                            if t and t['network']==group['id']:required.add(t['index'])
                        required.update(a['binding']['port_id'] for a in journal.get('nic_attached',{}).values()
                                        if a['binding']['network_id']==group['id'])
                        ports=[ports[i] for i in required]
                    if spare.get('network_id')==group['id'] and not journal.get('nic_attached'):
                        ports=ports[:len(group['members'])]
                    networks[group['id']]=dict(state='connected' if ports and all(p['connected'] for p in ports) else 'helper-ready',status=status,guest_connectivity='not-tested')
                except (ValueError,OSError) as error:
                    networks[group['id']]=dict(state='unknown',category=getattr(error,'category','helper-unavailable'),error=str(error),guest_connectivity='not-tested')
                    if count:state='error'
                    elif state!='error':state='unknown'
        result=dict(state=state,members=states,networks=networks,network_diagnostics=summarize(row,configs,states,networks),operation_id=operation,revision=row['revision'])
        if journal.get('hot'):
            # Read relay and switch ownership again under the execution lock.
            # An unresolved intent may only be reconciled by an explicit action.
            try:
                route=self.hot_network(dict(id=key,revision=row['revision']),observe=True)
                if 'choice' in route:
                    result['hot_route']=route
            except (ValueError,OSError,KeyError,IndexError) as error:
                result['hot_route']=dict(unknown=True,reason=str(error))
        if journal.get('nic_slots'):
            from vm_nic_add import view
            from vm_nic_remove import preview
            cards=[]
            for slot in journal['nic_slots']:
                item=view(row,journal,slot)
                pending_op=journal.get('nic_operations',{}).get(journal.get('nic_pending'),{})
                pending_req=pending_op.get('request',{})
                if item and (pending_req.get('vm_id'),pending_req.get('slot'))==(slot['vm'],slot['slot']) and pending_op.get('state')=='device_absent':
                    item.update(adapters=[],state='cleanup_pending')
                if item:
                    item['remove']=preview(row,journal,slot)
                    item['network']=slot['network_name']
                    item['saved']=journal.get('saved_slots',{}).get(network_plan.slot_key(slot))
                    cards.append(item)
                    networks[slot['network_id']].setdefault('temporary_adapters',[]).extend(item['adapters'])
            if cards:
                pending=journal.get('nic_pending')
                req=journal.get('nic_operations',{}).get(pending,{}).get('request',{})
                current=next((c for c in cards if (c['plan']['vm_id'],c['plan']['slot'])==
                              (req.get('vm_id'),req.get('slot'))),cards[0])
                result['nic_slots']=cards
                result['nic_hotplug']=dict(current,adapters=[a for c in cards for a in c['adapters']])
                if pending:result['nic_hotplug']['phase']=journal['nic_operations'][pending]['state']
                result['network_diagnostics']=summarize(row,configs,states,networks)
        if journal.get('nic_slot'):
            from vm_nic_add import view
            nic=view(row,journal)
            if nic:
                from vm_nic_remove import preview
                nic['remove']=preview(row,journal)
                if nic['operation_id']:
                    pending=journal['nic_operations'][nic['operation_id']]
                    nic['phase']=pending['state']
                    nic['recovery']='reconcile'
                    if pending['state']=='device_absent':
                        nic.update(adapters=[],state='cleanup_pending')
                result['nic_hotplug']=nic
                networks[nic['plan']['network_id']]['temporary_adapters']=nic['adapters']
                result['network_diagnostics']=summarize(row,configs,states,networks)
        if journal.get('routes'):
            from vm_live_nic import project
            network_plan.project_routes(result,journal,project(self.root,journal,key))
        return result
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

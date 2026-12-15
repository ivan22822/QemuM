"""Plan, convert and publish a new VM from an offline VirtualBox machine."""
import json
import os
from pathlib import Path
import secrets
import shutil
from vm_transfer_io import registrations, run
import tempfile
import threading
import time
import uuid

import vm
from vm_runtime import vm_lock
from vm_snapshot_store import Store
from vm_snapshots import image_tool
from vm_storage import safe_file, media
from vm_vbox import local, parse, readers, stamp, state, vbox_exe

RESERVE = 128*1024**2


def check_target(name, target, required):
    if (not target.is_absolute() or '..' in target.parts or not target.parent.is_dir()
            or os.path.lexists(target) or target == vm.ROOT):
        raise ValueError('Укажи новую папку внутри существующего каталога.')
    if os.name == 'nt':
        import ctypes
        if (len(target.drive) != 2 or ctypes.windll.kernel32.GetDriveTypeW(str(target.anchor)) != 3
                or any(':' in p or p.endswith((' ','.')) or Path(p).is_reserved() for p in target.parts[1:])):
            raise ValueError('Выбери папку на локальном несъёмном диске.')
        filesystem = ctypes.create_unicode_buffer(64)
        if not ctypes.windll.kernel32.GetVolumeInformationW(str(target.anchor),None,0,None,None,None,filesystem,len(filesystem)):
            raise OSError('Не удалось проверить файловую систему.')
        if filesystem.value.upper() in ('FAT','FAT32'):
            raise ValueError('FAT/FAT32 не поддерживается.')
    safe_file(target/'disk-0.qcow2')
    config = vm.config_path(name)
    safe_file(config)
    if os.path.lexists(config) or config.with_suffix('.json.disabled').exists() or Store(vm.ROOT,name).folder.exists():
        raise ValueError('Имя уже используется или сохранились данные старой ВМ.')
    free = shutil.disk_usage(target.parent).free
    if free < required:
        raise ValueError('Недостаточно места. Нужно {} байт, доступно {}.'.format(required,free))
    return free


def peers(target):
    ports, macs = set(), set()
    for other, data in registrations(vm.ROOT):
        if any(target in p.parents for p, _ in media(data)):
            raise ValueError('На папку уже ссылается ВМ '+other)
        ports.update((vm.qmp_port(other,data),data.get('guest_agent_port')))
        macs.update(str(n.get('mac','')).replace(':','').lower() for n in data.get('network_adapters',[]))
    return ports, macs


def preview(name, args):
    source, target = Path(args.get('path','')), Path(args.get('target',''))
    info = parse(source,args.get('standalone','bios-sata'))
    exe = vbox_exe()
    paths = [layer['path'] for disk in info['disks'] for layer in disk['chain']]
    paths = info.get('inputs',paths)
    if len(set(stamp(p)[:2] for p in paths)) != len(paths):
        raise ValueError('Диски используют общий слой. Создай отдельные полные копии.')
    with readers(set(paths+[source])):
        known = state(info,source,exe)
    required = RESERVE+sum(d['chain'][0]['size']*3 for d in info['disks'])
    if 'descriptor' in info:
        required += sum(d['chain'][0]['length'] for d in info['disks'])
    free = check_target(name,target,required)
    _, macs = peers(target)
    network = args.get('network')
    warnings = []
    if network not in ('nat','off'):
        warnings.append('Выбери NAT или отключение сети.')
    if args.get('offline') is not True:
        warnings.append('Подтверди штатное выключение и отсутствие сохранённого состояния.')
    if ('win' in info['os'].lower() and 'darwin' not in info['os'].lower() or 'machine' not in info):
        if args.get('driver') is not True:
            warnings.append('Проверь прошивку и драйвер загрузки. Для Windows нужен storahci или IDE, возможна повторная активация.')
    firmware = None
    if info['firmware'] == 'efi':
        if not args.get('bios'):
            warnings.append('Укажи доверенную единую прошивку OVMF x64 (.fd) для QEMU.')
        else:
            firmware = local(Path(args['bios']),'.fd')
            if not 1024**2 <= firmware.stat().st_size <= 16*1024**2:
                raise ValueError('Неверный размер OVMF.')
    detail = ['{} → {} · {}'.format(source.name,name,target),
              '{} · {} CPU · {} МиБ · {}'.format(info['os'],info['cores'],info['ram_mb'],info['firmware'].upper()),
              'VirtualBox: '+('выключена' if known else 'состояние неизвестно, необходимо подтверждение'),
              'Резерв с временными файлами {:,} байт · свободно {:,}'.format(required,free)]
    for i, d in enumerate(info['disks']):
        detail.append('Диск {} · {} {}:{} · {:,} байт · активный → базовый: {}'.format(
            i+1,d['model'],d['port'],d['unit'],d['chain'][0]['size'],' → '.join(str(l['path']) for l in d['chain'])))
    detail += ['Сеть: '+(', '.join(info['networks']) or 'нет данных')+' → '+str(network),
               'Конфликт исходного MAC: '+('да' if macs.intersection(info['macs']) else 'нет среди управляемых адаптеров'),
               'Канал QEMU Guest Agent: '+('включить, требуется агент в госте' if args.get('qga') is True else 'отключён'),
               'Новые QCOW2, MAC и порт QMP. RAM, история снимков, ISO, правила сети и EFI NVRAM не переносятся.',
               'Проверь драйвер диска и статический IP. Windows может запросить активацию. LUKS открывай только в госте.',
               'EFI использует -bios без постоянного NVRAM. Может понадобиться EFI/BOOT/BOOTX64.EFI.']+warnings
    if 'descriptor' in info:
        detail.insert(1,info['descriptor']+' · '+(info['manifest']+' · хеш OVF проверен, диски проверим при переносе'
                      if info['manifest'] else 'без манифеста, контрольные суммы недоступны'))
        detail.extend(d['chain'][0]['member'] for d in info['disks'])
    plan = dict(id=str(uuid.uuid4()),name=name,source=source,target=target,info=info,exe=exe,required=required,
                args=args.copy(),files={p:stamp(p) for p in paths+[source]+([firmware] if firmware else [])},
                known=known,network=network,firmware=firmware,expires=time.monotonic()+120)
    return plan, dict(operation_id='' if warnings else plan['id'],conflicts=warnings,
                      disk_count=len(info['disks']),controller=info['disks'][0]['model'].upper(),
                      required_bytes=required,free_bytes=free,detail='\r\n'.join(detail))


def check_plan(plan):
    if any(stamp(p) != before for p,before in plan['files'].items()):
        raise ValueError('Источник изменился. Повтори предпросмотр.')
    if parse(plan['source'],plan['args'].get('standalone','bios-sata')) != plan['info']:
        raise ValueError('Изменились активные диски.')
    if state(plan['info'],plan['source'],plan['exe']) != plan['known']:
        raise ValueError('Изменился статус VirtualBox.')


def config(plan):
    info, target, name = plan['info'], plan['target'], plan['name']
    ports, macs = peers(target)
    macs.update(info['macs'])
    start = secrets.randbelow(16384)
    for i in range(16384):
        port = 49152+(start+i)%16384
        if port not in ports and not vm.qmp_bind_error(port):
            break
    else:
        raise ValueError('Нет свободного порта QMP.')
    adapters = []
    if plan['network'] == 'nat':
        while True:
            mac = '525400'+secrets.token_hex(3)
            if mac not in macs:
                break
        adapters.append(dict(id='nat'+uuid.uuid4().hex[:8],model='e1000',type='user',mac=bytes.fromhex(mac).hex(':')))
    extras = []
    if plan['firmware']:
        extras += ['-bios',str(plan['firmware'])]
    first = info['disks'][0]
    for i,d in enumerate(info['disks'][1:],1):
        extras += vm.vbox_drive(str(target/('disk-%d.qcow2'%i)),'qcow2',d['bus'],d['port'],d['unit'],i)
    data = dict(label=name,cores=info['cores'],ram_mb=info['ram_mb'],launch_profile='auto',iso_path='',vga='std',
                disk_path=str(target/'disk-0.qcow2'),disk_format='qcow2',extra_args=extras,qmp_port=port,
                vbox_controller=[first['bus'],first['port'],first['unit']],network_adapters=adapters)
    if plan['args'].get('qga') is True:
        for i in range(1,16384):
            candidate = 49152+(port-49152+i)%16384
            if candidate not in ports and not vm.qmp_bind_error(candidate):
                data.update(guest_agent_enabled=True,guest_agent_port=candidate)
                break
        else:
            raise ValueError('Нет свободного порта QGA.')
    vm.build_args(name,data)
    return vm.assign_color(vm.ROOT,name,data)


def publish(src,dest):
    if os.name == 'nt':
        src.rename(dest)
    else:
        os.link(src,dest)


def execute(plan, progress, cancelled, commit):
    name, target = plan['name'], plan['target']
    def checkpoint():
        if cancelled():
            raise InterruptedError('Перенос отменён.')
    if time.monotonic() > plan['expires']:
        raise ValueError('Повтори предпросмотр. План устарел.')
    check_target(name,target,plan['required'])
    tool = image_tool(vm.qemu_executable)
    with readers(plan['files']), tempfile.TemporaryDirectory(dir=target.parent,prefix='.qemum-vbox-') as tmp:
        check_plan(plan)
        outputs = []
        for i,d in enumerate(plan['info']['disks']):
            checkpoint()
            layer = d['chain'][0]
            current, fmt = layer['path'],'vdi'
            if 'member' in layer:
                from vm_ovf import stage
                current, fmt = Path(tmp)/('source-%d.vmdk'%i),'vmdk'
                stage(layer,current,progress,checkpoint)
                checkpoint()
            elif len(d['chain']) > 1:
                progress('Полная копия активной цепочки '+str(i+1))
                current, fmt = Path(tmp)/('flat-%d.raw'%i),'raw'
                # VBoxManage may delegate copying to VBoxSVC. Wait for it before cleanup.
                run([plan['exe'],'clonemedium','disk',layer['id'],str(current),'--format','RAW'],lambda:False)
                if current.stat().st_size != layer['size']:
                    raise ValueError('Неверный размер полной копии.')
                checkpoint()
            output = Path(tmp)/('disk-%d.qcow2'%i)
            progress('Конвертация диска '+str(i+1))
            run([tool,'convert','-f',fmt,'-O','qcow2',str(current),str(output)],cancelled)
            checkpoint()
            progress('Сравнение и проверка диска '+str(i+1))
            run([tool,'compare','-f',fmt,'-F','qcow2',str(current),str(output)],cancelled)
            run([tool,'check','-f','qcow2',str(output)],cancelled)
            info = json.loads(run([tool,'info','-f','qcow2','--output=json',str(output)],cancelled))
            if info.get('format') != 'qcow2' or info.get('virtual-size') != layer['size'] or info.get('backing-filename'):
                raise ValueError('Размер или независимость копии не подтверждены.')
            outputs.append(output)
            progress('Проверено дисков',len(outputs),len(plan['info']['disks']))
        checkpoint()
        check_plan(plan)
        with vm_lock(vm.ROOT,':config-import'), vm_lock(vm.ROOT,name):
            check_target(name,target,RESERVE)
            data = config(plan)
            vm.ROOT.mkdir(exist_ok=True,parents=True)
            with tempfile.TemporaryDirectory(dir=vm.ROOT,prefix='.qemum-machine-') as temp:
                staged = Path(temp)/'registration.tmp'
                staged.write_text(json.dumps(data,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
                commit()
                target.mkdir()
                owned = []
                try:
                    for output in outputs:
                        dest = target/output.name
                        before = output.stat()
                        publish(output,dest)
                        owned.append((dest,before))
                    publish(staged,vm.config_path(name))
                except BaseException:
                    for dest,before in owned:
                        if dest.exists() and os.path.samestat(dest.lstat(),before):
                            dest.unlink()
                    if not any(target.iterdir()):
                        target.rmdir()
                    raise
    return dict(name=name,disks=len(outputs))


class Transfers:
    """One bounded import per manager, independent of the snapshot journal."""
    def __init__(self, service):
        self.service = service
        self.lock = threading.Lock()
        self.plan = self.row = None
        self.stop = threading.Event()

    def request(self,args):
        name = self.service.name(args)
        action = args.get('action')
        if action == 'preview':
            plan, view = preview(name,args)
            with self.lock:
                self.plan = plan if view['operation_id'] else None
            return view
        key = args.get('operation_id')
        with self.lock:
            if action == 'start':
                if self.row and not self.row['done']:
                    raise ValueError('Уже выполняется импорт.')
                plan = self.plan
                if not plan or plan['id'] != key or plan['name'] != name:
                    raise ValueError('Повтори предпросмотр.')
                self.plan = None
                self.stop.clear()
                self.row = dict(name=name,operation_id=key,phase='Проверка источника',done=False,can_cancel=True)
                self.service.pool.submit(self.work,plan)
            if not self.row or self.row['operation_id'] != key or self.row['name'] != name:
                raise ValueError('Задача не найдена.')
            if action == 'cancel':
                if not self.row['can_cancel']:
                    raise ValueError('Регистрация уже началась.')
                self.stop.set()
            return self.row.copy()

    def work(self,plan):
        def progress(phase,completed=None,total=None):
            with self.lock:
                self.row.update(phase=phase,completed=completed,total=total,
                                unit='disks' if phase=='Проверено дисков' else 'bytes')
        def commit():
            with self.lock:
                if self.stop.is_set():
                    raise InterruptedError('Перенос отменён.')
                self.row.update(phase='Регистрация',can_cancel=False)
        try:
            result = execute(plan,progress,self.stop.is_set,commit)
            outcome = dict(result=result)
        except Exception as error:
            outcome = dict(error=str(error) or type(error).__name__)
        with self.lock:
            self.row.update(outcome,done=True,can_cancel=False)

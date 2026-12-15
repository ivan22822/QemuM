"""Read-only schema-1 inspection and independent, offline ZIP recovery."""
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import tempfile
import time
import uuid
import zipfile

import vm
from vm_runtime import vm_lock
from vm_snapshot_service import MIN_FREE, TTL
from vm_snapshots import image_tool
from vm_transfer_io import registrations, run, readers
from vm_storage import media, safe_file

MAX_DISKS = 16
MAX_BYTES = 16 * 1024**4
BLOCK = 4 * 1024**2


def unique(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError('Повтор ключа в manifest.json.')
    return result


@contextmanager
def archive(path):
    if os.name == 'nt' and (not re.fullmatch('[a-zA-Z]:', path.drive) or ':' in str(path)[2:]):
        raise ValueError('Выбери локальный ZIP без перенаправлений.')
    safe_file(path)
    if not path.is_absolute() or path.suffix.lower() != '.zip' or not path.is_file():
        raise ValueError('Выбери локальный ZIP-файл.')
    with readers([path]), path.open('rb') as stream:
        # Bound central directory allocation before ZipFile builds its entry list.
        end = zipfile._EndRecData(stream)
        if not end or end[4] > MAX_DISKS + 2 or not 0 < end[5] <= 1024**2:
            raise ValueError('Повреждён ZIP или превышен лимит записей.')
        with zipfile.ZipFile(stream) as z:
            yield z


def settings(saved):
    launch = {}
    if saved is not None:
        if not isinstance(saved, dict) or saved.get('schema_version') != 1 or not isinstance(saved.get('launch'), dict):
            raise ValueError('Неизвестная версия параметров ВМ.')
        launch = saved['launch']
    data = dict(cores=2, ram_mb=2048, screen_width=1280, screen_height=720, vga='std')
    for key in data:
        if key in launch:
            data[key] = launch[key]
    for key, limit in [('cores', 256), ('ram_mb', 1048576)]:
        if type(data[key]) is not int or not 1 <= data[key] <= limit:
            raise ValueError('Некорректное значение ' + key)
    vm.resolution(data)
    if data['vga'] not in ('std', 'virtio', 'qxl', 'cirrus', 'none'):
        raise ValueError('Неизвестная модель видеоадаптера.')
    adapters = launch.get('network_adapters') or []
    if not isinstance(adapters, list) or not all(isinstance(a, dict) for a in adapters):
        raise ValueError('Некорректные параметры сети.')
    data['excluded_macs'] = [str(a.get('mac', '')).lower() for a in adapters]
    return data


def inspect(z):
    entries = {}
    for item in z.infolist():
        name = item.orig_filename
        if (name in entries or name != item.filename or
                not re.fullmatch(r'manifest\.json|README\.txt|disk-[0-9]{1,2}\.(qcow2|raw)', name)
                or item.flag_bits & ~0x808 or item.compress_type != zipfile.ZIP_STORED
                or item.compress_size != item.file_size or item.external_attr & 0x410
                or stat.S_IFMT(item.external_attr >> 16) not in (0, stat.S_IFREG)):
            raise ValueError('Недопустимая запись ZIP, ссылка, сжатие или повтор имени.')
        entries[name] = item
    if 'manifest.json' not in entries or entries.pop('manifest.json').file_size > 1024**2:
        raise ValueError('Нет manifest.json или превышен лимит 1 МиБ.')
    if 'README.txt' in entries:
        if entries.pop('README.txt').file_size > 65536:
            raise ValueError('Превышен размер README.')
        z.read('README.txt')
    doc = json.loads(z.read('manifest.json').decode('utf-8'), object_pairs_hook=unique)
    if (not isinstance(doc, dict) or doc.get('kind') != 'independent-disk-backup'
            or type(doc.get('schema')) is not int or doc['schema'] != 1 or doc.get('ram_included', False) is not False):
        raise ValueError('Поддерживается только independent-disk-backup версии 1 без RAM.')
    disks = doc.get('disks')
    if not isinstance(disks, list) or not 1 <= len(disks) <= MAX_DISKS:
        raise ValueError('Ожидается от 1 до 16 дисков.')
    required = MIN_FREE
    for i, row in enumerate(disks):
        if not isinstance(row, dict) or row.get('format') not in ('qcow2', 'raw'):
            raise ValueError('Поддерживаются только диски qcow2 и raw.')
        name = 'disk-{}.{}'.format(i, row['format'])
        sha = row.get('sha256')
        if (row.get('file') != name or name not in entries
                or any(type(row.get(k)) is not int or not 0 < row[k] <= MAX_BYTES for k in ('bytes', 'virtual_size'))
                or entries.pop(name).file_size != row['bytes']
                or sha is not None and (not isinstance(sha, str) or not re.fullmatch('[a-fA-F0-9]{64}', sha))):
            raise ValueError('Неверные данные manifest.json для ' + name)
        required += row['bytes']
        if row['format'] == 'raw':
            if row['virtual_size'] != row['bytes']:
                raise ValueError('Неверный размер RAW.')
            required += row['bytes'] * 2 + MIN_FREE
    if entries or sum(row['virtual_size'] for row in disks) > MAX_BYTES or required > MAX_BYTES:
        raise ValueError('Лишние записи или превышен лимит 16 ТиБ.')
    return disks, settings(doc.get('parameters')), required, doc.get('parameters') is not None


def fingerprint(z):
    s = os.fstat(z.fp.fileno())
    return (s.st_dev, s.st_ino, s.st_size, s.st_mtime_ns,
            [(i.filename, i.CRC, i.file_size, i.header_offset) for i in z.infolist()])


def conflicts(name, target, required):
    if not target.is_absolute() or '..' in target.parts or not target.parent.is_dir():
        raise ValueError('Укажи новую папку внутри существующего каталога.')
    if os.name == 'nt':
        import ctypes
        if (not re.fullmatch('[a-zA-Z]:', target.drive) or ctypes.windll.kernel32.GetDriveTypeW(str(target.anchor)) != 3
                or any(':' in p or p.endswith((' ', '.')) or Path(p).is_reserved() for p in target.parts[1:])):
            raise ValueError('Нужен корректный путь на локальном несъёмном диске.')
        filesystem = ctypes.create_unicode_buffer(64)
        if not ctypes.windll.kernel32.GetVolumeInformationW(str(target.anchor), None, 0, None, None, None, filesystem, len(filesystem)):
            raise OSError('Не удалось проверить файловую систему.')
        if filesystem.value.upper() in ('FAT', 'FAT32'):
            raise ValueError('Восстановление на FAT/FAT32 не поддерживается.')
    safe_file(target / 'disk-0.qcow2')
    safe_file(vm.config_path(name))
    free = shutil.disk_usage(target.parent).free
    issues = []
    from vm_snapshot_store import Store
    if Store(vm.ROOT, name).folder.exists() or vm.config_path(name).with_suffix('.json.disabled').exists():
        issues.append('У этого имени остались снимки или отключённая регистрация.')
    if os.path.lexists(vm.config_path(name)):
        issues.append('Имя ВМ уже занято.')
    if os.path.lexists(target):
        issues.append('Целевая папка или файл уже существует. Выбери новую папку.')
    for other, peer in registrations(vm.ROOT):
        if any(target in path.parents for path, _ in media(peer)):
            issues.append('На папку уже ссылается ВМ ' + other + '.')
    if free < required:
        issues.append('Недостаточно свободного места.')
    return free, issues


def preview(name, args):
    if not all(isinstance(args.get(key), str) and args[key].strip() for key in ('path','target')):
        raise ValueError('Выбери архив и новую папку дисков.')
    source, target = Path(args['path']), Path(args['target'])
    with archive(source) as z:
        disks, data, required, saved = inspect(z)
        stamp = fingerprint(z)
    free, issues = conflicts(name, target, required)
    plan = dict(id=str(uuid.uuid4()), action='zip-restore', name=name, source=str(source),
                target=str(target), stamp=stamp, expires=time.time()+TTL, required_bytes=required)
    lines = ['independent-disk-backup · версия 1 · manifest.json',
             'Новая ВМ: {} → {}'.format(name, target),
             'Нужно с резервом: {:,} байт · свободно: {:,} байт'.format(required, free)]
    for row in disks:
        lines.append('{} · {:,} байт · виртуально {:,} · {}'.format(
            row['file'], row['bytes'], row['virtual_size'], 'CRC + SHA-256' if row.get('sha256') else 'только CRC'))
    lines += [('Параметры из архива и значения по умолчанию' if saved else 'По умолчанию') +
              ': {cores} CPU, {ram_mb} МиБ, {screen_width}×{screen_height}, {vga}'.format(**data),
              'Независимые QCOW2 (RAW конвертируется), VirtIO, новый QMP и MAC, один NAT.',
              'Не переносятся состояние RAM, сеанс, ISO, пути источника, ID, MAC, сеть и дополнительные аргументы.',
              'Запуск только по запросу.'] + issues
    return plan, dict(operation_id='' if issues else plan['id'], name=name, target=str(target),
                      schema=1, disks=disks, required_bytes=required, free_bytes=free,
                      conflicts=issues, detail='\r\n'.join(lines))


def image_command(exe, args, cancelled):
    return run([exe, *args], cancelled)


def validate_image(path, size, exe, cancelled):
    # Reject references to external storage before invoking the image driver.
    with path.open('rb') as stream:
        h = stream.read(104)
    version = int.from_bytes(h[4:8], 'big')
    if (len(h) < 104 or h[:4] != b'QFI\xfb' or version not in (2, 3)
            or any(h[8:20] + h[32:36] + h[60:64]) or int.from_bytes(h[24:32], 'big') != size
            or version == 3 and int.from_bytes(h[72:80], 'big') & 4):
        raise ValueError('Ожидается автономный QCOW2 без снимков, шифрования и внешних данных.')
    info = json.loads(image_command(exe, ['info', '-f', 'qcow2', '--output=json', str(path)], cancelled))
    if (info.get('format') != 'qcow2' or info.get('virtual-size') != size or info.get('snapshots')
            or info.get('backing-filename') or info.get('encrypted')):
        raise ValueError('Не подтверждены формат, размер или независимость QCOW2.')
    image_command(exe, ['check', '-f', 'qcow2', '--output=json', str(path)], cancelled)


def configuration(name, target, data, count):
    ports, macs = set(), set(data.pop('excluded_macs'))
    for other, peer in registrations(vm.ROOT):
        ports.update((vm.qmp_port(other, peer), peer.get('guest_agent_port')))
        macs.update(str(n.get('mac', '')).lower() for n in peer.get('network_adapters', []))
    start = secrets.randbelow(16384)
    for i in range(16384):
        port = 49152 + (start+i) % 16384
        if port not in ports and not vm.qmp_bind_error(port):
            break
    else:
        raise ValueError('Нет свободного порта QMP.')
    mac = '52:54:00:' + secrets.token_bytes(3).hex(':')
    while mac in macs:
        mac = '52:54:00:' + secrets.token_bytes(3).hex(':')
    extras = []
    for i in range(1, count):
        path = str(target / ('disk-%d.qcow2' % i)).replace(',', ',,')
        extras.extend(['-drive', 'file=' + path + ',format=qcow2,if=virtio'])
    config = dict(data, label=name, disk_path=str(target/'disk-0.qcow2'), disk_format='qcow2',
                  iso_path='', extra_args=extras, qmp_port=port,
                  network_adapters=[dict(id='net'+uuid.uuid4().hex[:8], type='user', model='virtio-net-pci', mac=mac)])
    vm.build_args(name, config)
    return vm.assign_color(vm.ROOT, name, config)


def publish(source, target):
    if os.name == 'nt':
        source.rename(target)  # Windows refuses replacement.
    else:
        os.link(source, target)


def execute(plan, progress, cancelled, commit):
    name, target = plan['name'], Path(plan['target'])
    if time.time() > plan['expires']:
        raise ValueError('План устарел. Повтори предпросмотр.')
    def checkpoint():
        if cancelled():
            raise InterruptedError('Восстановление отменено.')
    with archive(Path(plan['source'])) as z:
        disks, data, required, _ = inspect(z)
        if fingerprint(z) != plan['stamp']:
            raise ValueError('ZIP изменился. Повтори предпросмотр.')
        _, issues = conflicts(name, target, required)
        if issues:
            raise ValueError(' '.join(issues))
        exe = image_tool(vm.qemu_executable)
        total = sum(d['bytes'] for d in disks)
        done = 0
        with tempfile.TemporaryDirectory(dir=target.parent, prefix='.qemum-restore-') as folder:
            stage = Path(folder)
            for i, row in enumerate(disks):
                checkpoint()
                path = stage / row['file']
                checksum = hashlib.sha256()
                with z.open(row['file']) as src, path.open('xb') as dst:
                    while True:
                        checkpoint()
                        block = src.read(BLOCK)
                        if not block:
                            break
                        dst.write(block)
                        checksum.update(block)
                        done += len(block)
                        progress('Распаковка ' + path.name, done, total)
                    dst.flush()
                    os.fsync(dst.fileno())
                if path.stat().st_size != row['bytes'] or row.get('sha256') and checksum.hexdigest() != row['sha256'].lower():
                    raise ValueError('Размер или SHA-256 не совпадает: ' + path.name)
                checkpoint()
                if row['format'] == 'raw':
                    output = path.with_suffix('.qcow2')
                    progress('Конвертация RAW ' + path.name)
                    image_command(exe, ['convert', '-f', 'raw', '-O', 'qcow2', str(path), str(output)], cancelled)
                    checkpoint()
                    image_command(exe, ['compare', '-f', 'raw', '-F', 'qcow2', str(path), str(output)], cancelled)
                    path = output
                progress('Проверка ' + path.name)
                validate_image(path, row['virtual_size'], exe, cancelled)
            checkpoint()
            if fingerprint(z) != plan['stamp']:
                raise ValueError('ZIP изменился во время чтения.')
            with vm_lock(vm.ROOT, ':config-import'), vm_lock(vm.ROOT, name):
                _, issues = conflicts(name, target, MIN_FREE)
                if issues:
                    raise ValueError(' '.join(issues))
                config = configuration(name, target, data, len(disks))
                vm.ROOT.mkdir(parents=True, exist_ok=True)
                with tempfile.TemporaryDirectory(dir=vm.ROOT, prefix='.qemum-config-') as temp:
                    staged = Path(temp)/'machine.tmp'
                    staged.write_text(json.dumps(config, ensure_ascii=False, indent=2)+'\n', encoding='utf-8')
                    commit()
                    target.mkdir()
                    owned = []
                    try:
                        for i in range(len(disks)):
                            disk = target / ('disk-%d.qcow2' % i)
                            original = (stage/disk.name).stat()
                            publish(stage/disk.name, disk)
                            owned.append((disk, original))
                        publish(staged, vm.config_path(name))
                    except BaseException:
                        for disk, original in owned:
                            if disk.exists() and os.path.samestat(original, disk.lstat()):
                                disk.unlink()
                        if not any(target.iterdir()):
                            target.rmdir()
                        raise
    return dict(name=name, target=str(target), disks=len(disks))

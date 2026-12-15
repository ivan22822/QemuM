"""Extra media validation, QEMU slot allocation, pure-Python ISO9660+Joliet builder and Windows autounattend."""
from datetime import datetime, timezone
import hashlib
import os
from pathlib import Path
import re
import struct
import tempfile

MEDIA_KINDS = ('iso', 'floppy', 'disk', 'folder')
DISK_BUSES = ('virtio', 'sata', 'ide')
DISK_FORMAT_BY_SUFFIX = {
    '.qcow2': 'qcow2',
    '.qcow': 'qcow',
    '.raw': 'raw',
    '.img': 'raw',
    '.vdi': 'vdi',
    '.vhdx': 'vhdx',
    '.vmdk': 'vmdk',
    '.vhd': 'vpc',
}
VALID_DISK_FORMATS = ('qcow2', 'qcow', 'raw', 'vdi', 'vhdx', 'vmdk', 'vpc')
VIRTIO_WIN_DOWNLOAD_URL = 'https://fedorapeople.org/groups/virt/virtio-win/direct-downloads/stable-virtio/virtio-win.iso'
MAX_EXTRA_MEDIA = 16
MAX_FOLDER_FILES = 4096
MAX_FOLDER_BYTES = 512 * 1024 * 1024  # 512 MiB
SECTOR_SIZE = 2048


def _file_key(value):
    try:
        return os.path.normcase(str(Path(value).resolve()))
    except OSError:
        return os.path.normcase(str(value))


def _ascii_only(value):
    return all(ord(ch) < 128 for ch in str(value))


def _windows_short_path(path_str):
    if os.name != 'nt' or _ascii_only(path_str):
        return path_str
    try:
        import ctypes
        buf = ctypes.create_unicode_buffer(32768)
        n = ctypes.windll.kernel32.GetShortPathNameW(str(path_str), buf, len(buf))
        if n > 0 and _ascii_only(buf.value):
            return buf.value
    except Exception:
        pass
    return path_str


def escape_qemu_value(value):
    return str(_windows_short_path(value)).replace(',', ',,')


def detect_disk_format(path, explicit=None):
    if explicit:
        fmt = str(explicit).strip().lower()
        if fmt not in VALID_DISK_FORMATS:
            raise ValueError('Неподдерживаемый формат дополнительного диска: ' + fmt)
        return fmt
    suffix = Path(path).suffix.lower()
    if suffix in DISK_FORMAT_BY_SUFFIX:
        return DISK_FORMAT_BY_SUFFIX[suffix]
    raise ValueError('Не удалось определить формат дополнительного диска по расширению: ' + str(path))


def normalize_extra_media(data):
    """Validate and return normalized list of extra_media dicts without mutating input."""
    raw = data.get('extra_media')
    if raw is None:
        return []
    if not isinstance(raw, list):
        raise ValueError('extra_media должен быть массивом объектов JSON.')
    if len(raw) > MAX_EXTRA_MEDIA:
        raise ValueError('Слишком много дополнительных носителей (максимум {}).'.format(MAX_EXTRA_MEDIA))

    result = []
    seen_paths = set()
    main_disk = data.get('disk_path') or ''
    main_iso = data.get('iso_path') or ''
    main_disk_key = _file_key(main_disk) if main_disk else None
    main_iso_key = _file_key(main_iso) if main_iso else None
    floppy_count = 0

    for idx, item in enumerate(raw):
        if not isinstance(item, dict):
            raise ValueError('Элемент extra_media[{}] должен быть объектом JSON.'.format(idx))
        kind = item.get('kind')
        if kind not in MEDIA_KINDS:
            raise ValueError('Неизвестный тип дополнительного носителя: ' + str(kind))
        path_val = item.get('path')
        if not isinstance(path_val, str) or not path_val.strip():
            raise ValueError('Укажи путь для дополнительного носителя #{}.'.format(idx + 1))
        path_str = path_val.strip()
        if '\x00' in path_str or any(ord(ch) < 32 for ch in path_str):
            raise ValueError('Путь дополнительного носителя содержит недопустимые символы.')
        if not Path(path_str).is_absolute():
            raise ValueError('Для дополнительного носителя нужен абсолютный путь: ' + path_str)

        key = _file_key(path_str)
        if key in seen_paths:
            raise ValueError('Носитель указан дважды: ' + path_str)
        seen_paths.add(key)

        if main_disk_key and key == main_disk_key:
            raise ValueError('Дополнительный носитель совпадает с основным диском VM: ' + path_str)
        if kind == 'iso' and main_iso_key and key == main_iso_key:
            raise ValueError('Этот ISO уже подключён как основной установочный образ: ' + path_str)

        if kind in ('iso', 'folder'):
            readonly = True
        elif kind == 'floppy':
            readonly = item.get('readonly', True)
            if type(readonly) is not bool:
                raise ValueError('Параметр readonly должен быть логическим значением.')
            floppy_count += 1
            if floppy_count > 2:
                raise ValueError('QEMU поддерживает не более двух образов дискет (A: и B:).')
        else:  # disk
            readonly = item.get('readonly', False)
            if type(readonly) is not bool:
                raise ValueError('Параметр readonly должен быть логическим значением.')

        if kind == 'disk':
            bus = item.get('bus', 'virtio')
            if bus not in DISK_BUSES:
                raise ValueError('Шина дополнительного диска должна быть virtio, sata или ide.')
            fmt = detect_disk_format(path_str, item.get('format'))
        elif kind == 'floppy':
            bus = 'floppy'
            fmt = 'raw'
        else:
            bus = 'auto'
            fmt = 'raw'

        media_id = item.get('id')
        if media_id is not None:
            if not isinstance(media_id, str) or not re.fullmatch(r'[A-Za-z][A-Za-z0-9_-]{0,31}', media_id):
                raise ValueError('Некорректный id дополнительного носителя: ' + str(media_id))
        else:
            media_id = 'media' + str(idx)

        entry = dict(id=media_id, kind=kind, path=path_str, readonly=readonly, bus=bus)
        if kind == 'disk':
            entry['format'] = fmt
        result.append(entry)

    auto = data.get('windows_autounattend', False)
    if type(auto) is not bool:
        raise ValueError('windows_autounattend должен быть логическим значением.')
    if auto:
        disk_bus = data.get('disk_bus', 'virtio')
        if disk_bus != 'virtio' or data.get('vbox_controller'):
            raise ValueError('Автоподготовка драйверов Windows (autounattend.xml) доступна только для контроллера VirtIO.')
        if not any(m['kind'] in ('iso', 'folder') for m in result):
            raise ValueError('Для автоподготовки драйверов Windows (autounattend.xml) подключи virtio-win.iso или папку с драйверами.')
    return result


def check_extra_args_conflicts(data, items):
    """Detect conflicts between managed extra_media / primary storage and manual extra_args."""
    extras = data.get('extra_args', [])
    if not extras:
        return
    has_floppy = any(m['kind'] == 'floppy' for m in items)
    has_extra_cd = any(m['kind'] in ('iso', 'folder') for m in items) or bool(data.get('windows_autounattend'))
    for idx, arg in enumerate(extras):
        flag = arg.split('=', 1)[0]
        if flag in ('-fda', '-fdb') and has_floppy:
            raise ValueError('Конфликт Extra args ({}) с подключённой дискетой в «Диски и драйверы».'.format(flag))
        if flag == '-drive' and idx + 1 < len(extras):
            val = extras[idx + 1]
            if re.search(r'(?:^|,)id=qemum-(?:disk0|media\d+|autounattend|cd0)(?:,|$)', val):
                raise ValueError('Конфликт id в Extra args с управляемыми дисками менеджера: ' + val)
            if has_floppy and 'if=floppy' in val:
                raise ValueError('Конфликт Extra args (if=floppy) с дискетами из «Диски и драйверы».')
        if flag == '-device' and idx + 1 < len(extras):
            val = extras[idx + 1]
            if re.search(r'(?:^|,)id=qemum-(?:ahci\d+|media\d+)(?:,|$)', val):
                raise ValueError('Конфликт id контроллера в Extra args с менеджером: ' + val)
            if has_extra_cd and re.search(r'(?:^|,)bus=ide\.[0-5](?:,|$)', val):
                raise ValueError('Конфликт ручного слота bus=ide.X в Extra args с дополнительными носителями: ' + val)


def windows_compatibility_warnings(data, items=None):
    """Return human-readable warnings for known Windows + WHPX / path caveats."""
    warnings = []
    items = normalize_extra_media(data) if items is None else items
    disk_bus = data.get('disk_bus', 'virtio')
    profile = data.get('launch_profile', 'whpx')
    settings = data.get('launch_profile_settings') or {}
    vga = data.get('vga', 'std')
    irqchip_off = (
        profile in ('whpx-compatible', 'whpx-windows')
        or 'kernel-irqchip=off' in str(settings.get('options', ''))
    )
    is_whpx = profile in ('whpx', 'auto', 'whpx-cpu-limited', 'whpx-qemu64') or (
        settings.get('accelerator') == 'whpx' and not irqchip_off
    )
    if disk_bus == 'sata' and is_whpx and not irqchip_off:
        warnings.append(
            'SATA (Windows) с профилем WHPX (kernel-irqchip=on) может зависать при загрузке Windows 11. '
            'Рекомендуется контроллер VirtIO + virtio-win.iso (со стандартным WHPX) или профиль «WHPX · Windows (kernel-irqchip=off)».'
        )
    if vga == 'virtio' and (disk_bus == 'sata' or data.get('windows_autounattend')):
        warnings.append(
            'Видеоадаптер virtio-vga на этапе установки Windows (WinPE) может вызывать зависание; '
            'для установки рекомендуется std, а после установки virtio-win-guest-tools можно переключить на virtio.'
        )
    if data.get('windows_autounattend'):
        warnings.append(
            'Автоподготовка драйверов (autounattend.xml) не меняет язык, разметку и учётную запись, '
            'но на кастомных сборках Windows ISO со встроенным autounattend.xml её лучше отключить.'
        )
    for item in items:
        p = item['path']
        if any(ord(ch) > 127 for ch in p):
            warnings.append(
                'Путь содержит не-ASCII символы (кириллицу): {}. Некоторые сборки QEMU на Windows не открывают '
                'не-ASCII пути через -drive — при ошибке переместите файл в папку с латинским путём.'.format(p)
            )
            break
    return warnings


def build_autounattend_xml():
    """Minimal autounattend.xml: only VirtIO storage DriverPaths + FirstLogonCommands for guest tools.

    Intentionally does NOT configure language, disk partitioning, product key, OOBE or user accounts.
    """
    driver_entries = []
    key_index = 1
    # Only include viostor\w11\amd64 (never both w11 and w10 together, which causes
    # Windows 11 Setup 0x80070103 - 0x40031 ERROR_NO_MORE_ITEMS on duplicate viostor.inf).
    for drive in ('C', 'D', 'E', 'F'):
        driver_entries.append(
            '          <PathAndCredentials wcm:action="add" wcm:keyValue="{k}">\r\n'
            '            <Path>{d}:\\viostor\\w11\\amd64</Path>\r\n'
            '          </PathAndCredentials>'.format(k=key_index, d=drive)
        )
        key_index += 1
    driver_xml = '\r\n'.join(driver_entries)
    cmd = (
        'cmd.exe /c for %d in (D E F G) do '
        'if exist %d:\\virtio-win-guest-tools.exe '
        'start /wait "" "%d:\\virtio-win-guest-tools.exe" /install /quiet /norestart'
    )
    return (
        '<?xml version="1.0" encoding="utf-8"?>\r\n'
        '<unattend xmlns="urn:schemas-microsoft-com:unattend"\r\n'
        '          xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">\r\n'
        '  <settings pass="windowsPE">\r\n'
        '    <component name="Microsoft-Windows-PnpCustomizationsWinPE"\r\n'
        '               processorArchitecture="amd64"\r\n'
        '               publicKeyToken="31bf3856ad364e35"\r\n'
        '               language="neutral"\r\n'
        '               versionScope="nonSxS">\r\n'
        '      <DriverPaths>\r\n'
        '{drivers}\r\n'
        '      </DriverPaths>\r\n'
        '    </component>\r\n'
        '  </settings>\r\n'
        '  <settings pass="oobeSystem">\r\n'
        '    <component name="Microsoft-Windows-Shell-Setup"\r\n'
        '               processorArchitecture="amd64"\r\n'
        '               publicKeyToken="31bf3856ad364e35"\r\n'
        '               language="neutral"\r\n'
        '               versionScope="nonSxS">\r\n'
        '      <FirstLogonCommands>\r\n'
        '        <SynchronousCommand wcm:action="add">\r\n'
        '          <Order>1</Order>\r\n'
        '          <Description>Install VirtIO Guest Tools</Description>\r\n'
        '          <CommandLine>{cmd}</CommandLine>\r\n'
        '        </SynchronousCommand>\r\n'
        '      </FirstLogonCommands>\r\n'
        '    </component>\r\n'
        '  </settings>\r\n'
        '</unattend>\r\n'
    ).format(drivers=driver_xml, cmd=cmd.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;').replace('"', '&quot;'))


# --- Pure-Python ISO9660 + Joliet (UTF-16BE) builder ---

def _both16(val):
    return struct.pack('<H', val) + struct.pack('>H', val)


def _both32(val):
    return struct.pack('<I', val) + struct.pack('>I', val)


def _iso_datetime_7(dt):
    return bytes([
        max(0, dt.year - 1900),
        dt.month,
        dt.day,
        dt.hour,
        dt.minute,
        dt.second,
        0,
    ])


def _iso_datetime_17(dt):
    return dt.strftime('%Y%m%d%H%M%S00').encode('ascii') + b'\x00'


def _iso_short_name(name, is_dir, used):
    """Generate a unique ISO9660 Level 1 d-character name (8.3 for files, 8 for dirs)."""
    clean = lambda s: re.sub(r'[^A-Z0-9_]', '_', s.upper())
    if is_dir:
        base = clean(name)[:8] or 'DIR'
        candidate = base
        counter = 1
        while candidate in used:
            suffix = str(counter)
            candidate = base[:8 - len(suffix)] + suffix
            counter += 1
        used.add(candidate)
        return candidate.encode('ascii')
    stem, dot, ext = name.rpartition('.')
    if not dot:
        stem, ext = name, ''
    stem_c = clean(stem)[:8] or 'FILE'
    ext_c = clean(ext)[:3]
    candidate = (stem_c + '.' + ext_c) if ext_c else stem_c
    counter = 1
    while candidate in used:
        suffix = str(counter)
        s = stem_c[:8 - len(suffix)] + suffix
        candidate = (s + '.' + ext_c) if ext_c else s
        counter += 1
    used.add(candidate)
    return (candidate + ';1').encode('ascii')


def _joliet_name(name, is_dir, used):
    """Generate a unique Joliet UCS-2 (UTF-16BE) name (<= 64 chars)."""
    suffix = '' if is_dir else ';1'
    max_chars = 64 - len(suffix)
    cleaned = re.sub(r'[\x00-\x1f\\/:*?"<>|]', '_', name) or ('DIR' if is_dir else 'FILE')
    candidate = cleaned[:max_chars]
    counter = 1
    while candidate.lower() in used:
        tag = '_' + str(counter)
        if not is_dir and '.' in cleaned:
            stem, dot, ext = cleaned.rpartition('.')
            candidate = stem[:max(1, max_chars - len(tag) - len(ext) - 1)] + tag + '.' + ext
        else:
            candidate = cleaned[:max(1, max_chars - len(tag))] + tag
        counter += 1
    used.add(candidate.lower())
    return (candidate + suffix).encode('utf-16-be')


def _dir_record(extent_lba, data_len, dt, is_dir, ident_bytes):
    flags = 0x02 if is_dir else 0x00
    rec_len = 33 + len(ident_bytes)
    if rec_len % 2 == 1:
        rec_len += 1
        pad = b'\x00'
    else:
        pad = b''
    return (
        bytes([rec_len, 0])
        + _both32(extent_lba)
        + _both32(data_len)
        + _iso_datetime_7(dt)
        + bytes([flags, 0, 0])
        + _both16(1)
        + bytes([len(ident_bytes)])
        + ident_bytes
        + pad
    )


def _pack_directory(records):
    """Pack directory records into 2048-byte sectors without splitting any record across sectors."""
    out = bytearray()
    for rec in records:
        pos_in_sector = len(out) % SECTOR_SIZE
        if pos_in_sector + len(rec) > SECTOR_SIZE:
            out.extend(b'\x00' * (SECTOR_SIZE - pos_in_sector))
        out.extend(rec)
    rem = len(out) % SECTOR_SIZE
    if rem:
        out.extend(b'\x00' * (SECTOR_SIZE - rem))
    if not out:
        out.extend(b'\x00' * SECTOR_SIZE)
    return bytes(out)


def _build_path_table(dirs, lba_map, name_attr, big_endian):
    out = bytearray()
    endian = '>' if big_endian else '<'
    for idx, node in enumerate(dirs, start=1):
        ident = b'\x00' if idx == 1 else node[name_attr]
        parent_num = 1 if idx == 1 else node['parent_num']
        out.append(len(ident))
        out.append(0)
        out.extend(struct.pack(endian + 'I', lba_map[id(node)]))
        out.extend(struct.pack(endian + 'H', parent_num))
        out.extend(ident)
        if len(ident) % 2 == 1:
            out.append(0)
    return bytes(out)


def build_iso9660_image(target_path, file_entries, volume_id='QEMUM_DRV'):
    """Build a read-only ISO9660 + Joliet image from [(rel_posix_path, bytes_or_Path), ...]."""
    now = datetime.now(timezone.utc)
    # Build directory tree
    root = {'name': '', 'dirs': {}, 'files': [], 'iso_name': b'\x00', 'joliet_name': b'\x00'}
    for rel_path, source in file_entries:
        parts = [p for p in rel_path.replace('\\', '/').split('/') if p and p not in ('.', '..')]
        if not parts:
            continue
        cur = root
        for part in parts[:-1]:
            if part not in cur['dirs']:
                cur['dirs'][part] = {'name': part, 'dirs': {}, 'files': []}
            cur = cur['dirs'][part]
        cur['files'].append((parts[-1], source))

    # BFS order for ISO9660 path tables
    dirs = []
    queue = [(root, 1)]
    while queue:
        node, parent_num = queue.pop(0)
        node['num'] = len(dirs) + 1
        node['parent_num'] = parent_num
        dirs.append(node)
        used_iso = set()
        used_joliet = set()
        for child_name in sorted(node['dirs']):
            child = node['dirs'][child_name]
            child['iso_name'] = _iso_short_name(child_name, True, used_iso)
            child['joliet_name'] = _joliet_name(child_name, True, used_joliet)
            queue.append((child, node['num']))
        node['file_items'] = []
        for fname, source in sorted(node['files'], key=lambda x: x[0].lower()):
            size = len(source) if isinstance(source, (bytes, bytearray)) else Path(source).stat().st_size
            node['file_items'].append({
                'name': fname,
                'source': source,
                'size': size,
                'iso_name': _iso_short_name(fname, False, used_iso),
                'joliet_name': _joliet_name(fname, False, used_joliet),
            })

    # Layout sectors:
    # 0..15: system area
    # 16: PVD, 17: SVD (Joliet), 18: Terminator
    # Next: PVD path tables (L, M), SVD path tables (L, M), PVD dirs, SVD dirs, file extents
    # First pass: compute directory sizes (using dummy LBAs, record lengths don't depend on LBA values!)
    pvd_dir_sizes = {}
    svd_dir_sizes = {}
    for node in dirs:
        pvd_recs = [
            _dir_record(0, 0, now, True, b'\x00'),
            _dir_record(0, 0, now, True, b'\x01'),
        ]
        svd_recs = [
            _dir_record(0, 0, now, True, b'\x00'),
            _dir_record(0, 0, now, True, b'\x01'),
        ]
        for child_name in sorted(node['dirs']):
            child = node['dirs'][child_name]
            pvd_recs.append(_dir_record(0, 0, now, True, child['iso_name']))
            svd_recs.append(_dir_record(0, 0, now, True, child['joliet_name']))
        for fitem in node['file_items']:
            pvd_recs.append(_dir_record(0, fitem['size'], now, False, fitem['iso_name']))
            svd_recs.append(_dir_record(0, fitem['size'], now, False, fitem['joliet_name']))
        pvd_dir_sizes[id(node)] = len(_pack_directory(pvd_recs))
        svd_dir_sizes[id(node)] = len(_pack_directory(svd_recs))

    # Path table sizes also don't depend on LBAs
    dummy_lba = {id(n): 0 for n in dirs}
    pvd_pt_size = len(_build_path_table(dirs, dummy_lba, 'iso_name', False))
    svd_pt_size = len(_build_path_table(dirs, dummy_lba, 'joliet_name', False))
    pvd_pt_sectors = max(1, (pvd_pt_size + SECTOR_SIZE - 1) // SECTOR_SIZE)
    svd_pt_sectors = max(1, (svd_pt_size + SECTOR_SIZE - 1) // SECTOR_SIZE)

    cursor = 19
    pvd_pt_l_lba = cursor; cursor += pvd_pt_sectors
    pvd_pt_m_lba = cursor; cursor += pvd_pt_sectors
    svd_pt_l_lba = cursor; cursor += svd_pt_sectors
    svd_pt_m_lba = cursor; cursor += svd_pt_sectors

    pvd_dir_lba = {}
    for node in dirs:
        pvd_dir_lba[id(node)] = cursor
        cursor += pvd_dir_sizes[id(node)] // SECTOR_SIZE

    svd_dir_lba = {}
    for node in dirs:
        svd_dir_lba[id(node)] = cursor
        cursor += svd_dir_sizes[id(node)] // SECTOR_SIZE

    file_extents = []
    for node in dirs:
        for fitem in node['file_items']:
            fitem['lba'] = cursor
            sectors = (fitem['size'] + SECTOR_SIZE - 1) // SECTOR_SIZE
            file_extents.append((fitem['source'], fitem['size']))
            cursor += sectors

    total_sectors = cursor

    # Build final path tables and directory blocks with real LBAs
    pvd_pt_l = _build_path_table(dirs, pvd_dir_lba, 'iso_name', False).ljust(pvd_pt_sectors * SECTOR_SIZE, b'\x00')
    pvd_pt_m = _build_path_table(dirs, pvd_dir_lba, 'iso_name', True).ljust(pvd_pt_sectors * SECTOR_SIZE, b'\x00')
    svd_pt_l = _build_path_table(dirs, svd_dir_lba, 'joliet_name', False).ljust(svd_pt_sectors * SECTOR_SIZE, b'\x00')
    svd_pt_m = _build_path_table(dirs, svd_dir_lba, 'joliet_name', True).ljust(svd_pt_sectors * SECTOR_SIZE, b'\x00')

    by_num = {n['num']: n for n in dirs}
    pvd_dir_blocks = []
    svd_dir_blocks = []
    for node in dirs:
        parent = by_num[node['parent_num']]
        pvd_recs = [
            _dir_record(pvd_dir_lba[id(node)], pvd_dir_sizes[id(node)], now, True, b'\x00'),
            _dir_record(pvd_dir_lba[id(parent)], pvd_dir_sizes[id(parent)], now, True, b'\x01'),
        ]
        svd_recs = [
            _dir_record(svd_dir_lba[id(node)], svd_dir_sizes[id(node)], now, True, b'\x00'),
            _dir_record(svd_dir_lba[id(parent)], svd_dir_sizes[id(parent)], now, True, b'\x01'),
        ]
        for child_name in sorted(node['dirs']):
            child = node['dirs'][child_name]
            pvd_recs.append(_dir_record(pvd_dir_lba[id(child)], pvd_dir_sizes[id(child)], now, True, child['iso_name']))
            svd_recs.append(_dir_record(svd_dir_lba[id(child)], svd_dir_sizes[id(child)], now, True, child['joliet_name']))
        for fitem in node['file_items']:
            pvd_recs.append(_dir_record(fitem['lba'], fitem['size'], now, False, fitem['iso_name']))
            svd_recs.append(_dir_record(fitem['lba'], fitem['size'], now, False, fitem['joliet_name']))
        pvd_dir_blocks.append(_pack_directory(pvd_recs))
        svd_dir_blocks.append(_pack_directory(svd_recs))

    def make_vd(vd_type, vol_label_bytes, escape_seq, pt_size, pt_l, pt_m, root_lba, root_size):
        buf = bytearray(SECTOR_SIZE)
        buf[0] = vd_type
        buf[1:6] = b'CD001'
        buf[6] = 1
        buf[8:40] = b' ' * 32
        buf[40:72] = vol_label_bytes
        buf[80:88] = _both32(total_sectors)
        if escape_seq:
            buf[88:88 + len(escape_seq)] = escape_seq
        buf[120:124] = _both16(1)
        buf[124:128] = _both16(1)
        buf[128:132] = _both16(SECTOR_SIZE)
        buf[132:140] = _both32(pt_size)
        buf[140:144] = struct.pack('<I', pt_l)
        buf[148:152] = struct.pack('>I', pt_m)
        root_rec = _dir_record(root_lba, root_size, now, True, b'\x00')
        buf[156:156 + len(root_rec)] = root_rec
        buf[190:318] = b' ' * 128
        buf[318:446] = b' ' * 128
        buf[446:574] = b' ' * 128
        buf[574:702] = b' ' * 128
        buf[702:739] = b' ' * 37
        buf[739:776] = b' ' * 37
        buf[776:813] = b' ' * 37
        ts = _iso_datetime_17(now)
        buf[813:830] = ts
        buf[830:847] = ts
        buf[847:864] = b'0' * 16 + b'\x00'
        buf[864:881] = b'0' * 16 + b'\x00'
        buf[881] = 1
        return bytes(buf)

    pvd_label = re.sub(r'[^A-Z0-9_]', '_', volume_id.upper())[:32].encode('ascii').ljust(32, b' ')
    svd_label = volume_id[:16].encode('utf-16-be').ljust(32, b'\x00')
    pvd = make_vd(1, pvd_label, b'', pvd_pt_size, pvd_pt_l_lba, pvd_pt_m_lba, pvd_dir_lba[id(root)], pvd_dir_sizes[id(root)])
    svd = make_vd(2, svd_label, b'%/E', svd_pt_size, svd_pt_l_lba, svd_pt_m_lba, svd_dir_lba[id(root)], svd_dir_sizes[id(root)])
    term = bytearray(SECTOR_SIZE)
    term[0] = 255
    term[1:6] = b'CD001'
    term[6] = 1

    target = Path(target_path)
    target.parent.mkdir(parents=True, exist_ok=True)
    tmp = target.with_suffix('.iso.tmp')
    try:
        with tmp.open('wb') as out:
            out.write(b'\x00' * (16 * SECTOR_SIZE))
            out.write(pvd)
            out.write(svd)
            out.write(term)
            out.write(pvd_pt_l)
            out.write(pvd_pt_m)
            out.write(svd_pt_l)
            out.write(svd_pt_m)
            for block in pvd_dir_blocks:
                out.write(block)
            for block in svd_dir_blocks:
                out.write(block)
            for source, size in file_extents:
                if isinstance(source, (bytes, bytearray)):
                    out.write(source)
                else:
                    with Path(source).open('rb') as src:
                        while True:
                            chunk = src.read(65536)
                            if not chunk:
                                break
                            out.write(chunk)
                rem = size % SECTOR_SIZE
                if rem:
                    out.write(b'\x00' * (SECTOR_SIZE - rem))
            out.flush()
            os.fsync(out.fileno())
        os.replace(tmp, target)
    finally:
        if tmp.exists():
            tmp.unlink()
    return target


def collect_folder_entries(folder_path):
    """Safely walk a host driver folder (rejecting symlinks/junctions and enforcing caps)."""
    root = Path(folder_path)
    if not root.is_dir():
        raise ValueError('Папка с драйверами не найдена: ' + str(root))
    if os.path.normcase(os.path.abspath(root)) != os.path.normcase(str(root.resolve())):
        raise ValueError('Папка с драйверами не должна быть символической ссылкой: ' + str(root))
    entries = []
    total_bytes = 0
    for dirpath, dirnames, filenames in os.walk(root, followlinks=False):
        cur = Path(dirpath)
        # Skip/reject symlinks or reparse points inside
        safe_dirs = []
        for d in sorted(dirnames):
            dp = cur / d
            if dp.is_symlink() or (getattr(os.lstat(dp), 'st_file_attributes', 0) & 0x400):
                continue
            safe_dirs.append(d)
        dirnames[:] = safe_dirs
        for fname in sorted(filenames):
            fp = cur / fname
            if fp.is_symlink() or (getattr(os.lstat(fp), 'st_file_attributes', 0) & 0x400):
                continue
            st = fp.stat()
            total_bytes += st.st_size
            if len(entries) >= MAX_FOLDER_FILES:
                raise ValueError('В папке драйверов слишком много файлов (максимум {}).'.format(MAX_FOLDER_FILES))
            if total_bytes > MAX_FOLDER_BYTES:
                raise ValueError('Размер папки драйверов превышает лимит 512 МБ. Используйте ISO-образ.')
            rel = fp.relative_to(root).as_posix()
            entries.append((rel, fp))
    if not entries:
        raise ValueError('Папка с драйверами пуста: ' + str(root))
    return entries


def prepare_runtime_media(runtime_dir, vm_name, data):
    """Generate temporary read-only ISO images for folder entries and windows_autounattend.

    Returns dict mapping:
      - 'folders': {index: generated_iso_path}
      - 'autounattend': generated_iso_path or None
    """
    items = normalize_extra_media(data)
    out = {'folders': {}, 'autounattend': None}
    need_dir = any(m['kind'] == 'folder' for m in items) or bool(data.get('windows_autounattend'))
    if not need_dir:
        return out
    # Use ASCII-safe runtime directory to avoid QEMU Windows non-ASCII -drive issues
    # (e.g. when QemuM runs from a folder under "Документы" or a Cyrillic user profile).
    safe_vm = re.sub(r'[^A-Za-z0-9_-]', '_', vm_name) or 'vm'
    media_dir = Path(runtime_dir) / 'runtime' / 'media' / safe_vm
    if not _ascii_only(media_dir):
        media_dir = Path(tempfile.gettempdir()) / 'qemum-media' / safe_vm
    media_dir.mkdir(parents=True, exist_ok=True)
    for idx, item in enumerate(items):
        if item['kind'] == 'folder':
            entries = collect_folder_entries(item['path'])
            digest = hashlib.sha256(item['path'].encode('utf-8')).hexdigest()[:10]
            iso_path = media_dir / ('folder-{}-{}.iso'.format(idx, digest))
            build_iso9660_image(iso_path, entries, volume_id='QEMUM_DRV' + str(idx))
            out['folders'][idx] = str(iso_path)
    if data.get('windows_autounattend'):
        iso_path = media_dir / 'autounattend.iso'
        xml_bytes = build_autounattend_xml().encode('utf-8')
        build_iso9660_image(iso_path, [('autounattend.xml', xml_bytes)], volume_id='QEMUM_UNATTEND')
        out['autounattend'] = str(iso_path)
    return out


def build_extra_media_args(data, machine, has_primary_disk, has_primary_iso, disk_bus, vbox_controller=None, runtime_media=None):
    """Generate conflict-free QEMU CLI arguments for extra_media and windows_autounattend."""
    items = normalize_extra_media(data)
    check_extra_args_conflicts(data, items)
    runtime_media = runtime_media or {}
    folder_isos = runtime_media.get('folders') or {}
    autounattend_iso = runtime_media.get('autounattend')

    if not items and not data.get('windows_autounattend'):
        return []

    args = []
    # Track occupied slots on built-in controllers:
    # q35: built-in ich9-ahci has ide.0..ide.5 (unit=0); -cdrom uses ide.2
    # pc: built-in piix3-ide has index 0..3; -cdrom uses index=2
    if machine == 'q35':
        used_sata = set()
        if has_primary_disk:
            if vbox_controller and vbox_controller[0] == 'sata':
                used_sata.add(vbox_controller[1])
            elif not vbox_controller and disk_bus == 'sata':
                used_sata.add(0)
        if has_primary_iso:
            used_sata.add(2)
            # Keep extra CD-ROMs after ide.2 (-cdrom) so SeaBIOS -boot once=d boots primary ISO first.
            sata_order = (3, 4, 5, 1, 0)
        else:
            sata_order = (0, 1, 2, 3, 4, 5)
        free_sata = [p for p in sata_order if p not in used_sata]
        extra_ahci_added = False
        extra_ahci_port = 0

        def alloc_sata_bus():
            nonlocal extra_ahci_added, extra_ahci_port
            if free_sata:
                return 'ide.' + str(free_sata.pop(0))
            if not extra_ahci_added:
                args.extend(['-device', 'ahci,id=qemum-ahci1'])
                extra_ahci_added = True
            if extra_ahci_port >= 6:
                raise ValueError('Превышено максимальное число SATA-носителей.')
            bus_name = 'qemum-ahci1.' + str(extra_ahci_port)
            extra_ahci_port += 1
            return bus_name
    else:
        used_ide = set()
        if has_primary_disk:
            if vbox_controller and vbox_controller[0] == 'ide':
                used_ide.add(vbox_controller[1] * 2 + vbox_controller[2])
            elif not vbox_controller and disk_bus == 'ide':
                used_ide.add(0)
        if has_primary_iso:
            used_ide.add(2)
            # Keep extra CD-ROMs after index=2 (-cdrom) so SeaBIOS boots primary ISO first.
            ide_order = (3, 1, 0)
        else:
            ide_order = (0, 1, 2, 3)
        free_ide = [i for i in ide_order if i not in used_ide]
        extra_ahci_added = False
        extra_ahci_port = 0

        def alloc_pc_sata_bus():
            nonlocal extra_ahci_added, extra_ahci_port
            if not extra_ahci_added:
                args.extend(['-device', 'ahci,id=qemum-ahci0'])
                extra_ahci_added = True
            if extra_ahci_port >= 6:
                raise ValueError('Превышено максимальное число SATA-носителей на машине pc.')
            bus_name = 'qemum-ahci0.' + str(extra_ahci_port)
            extra_ahci_port += 1
            return bus_name

    floppy_index = 0
    for idx, item in enumerate(items):
        kind = item['kind']
        drive_id = 'qemum-media' + str(idx)
        if kind == 'iso':
            escaped = escape_qemu_value(item['path'])
            args.extend(['-drive', 'file=' + escaped + ',media=cdrom,readonly=on,if=none,id=' + drive_id])
            if machine == 'q35':
                args.extend(['-device', 'ide-cd,drive=' + drive_id + ',bus=' + alloc_sata_bus() + ',unit=0'])
            elif free_ide:
                slot = free_ide.pop(0)
                args.extend(['-device', 'ide-cd,drive=' + drive_id + ',bus=ide.' + str(slot // 2) + ',unit=' + str(slot % 2)])
            else:
                args.extend(['-device', 'ide-cd,drive=' + drive_id + ',bus=' + alloc_pc_sata_bus() + ',unit=0'])
        elif kind == 'folder':
            iso_path = folder_isos.get(idx) or (str(Path(item['path']) / '.pending-folder.iso'))
            escaped = escape_qemu_value(iso_path)
            args.extend(['-drive', 'file=' + escaped + ',media=cdrom,readonly=on,if=none,id=' + drive_id])
            if machine == 'q35':
                args.extend(['-device', 'ide-cd,drive=' + drive_id + ',bus=' + alloc_sata_bus() + ',unit=0'])
            elif free_ide:
                slot = free_ide.pop(0)
                args.extend(['-device', 'ide-cd,drive=' + drive_id + ',bus=ide.' + str(slot // 2) + ',unit=' + str(slot % 2)])
            else:
                args.extend(['-device', 'ide-cd,drive=' + drive_id + ',bus=' + alloc_pc_sata_bus() + ',unit=0'])
        elif kind == 'floppy':
            escaped = escape_qemu_value(item['path'])
            ro = ',readonly=on' if item['readonly'] else ''
            args.extend(['-drive', 'file=' + escaped + ',format=raw,if=floppy,index=' + str(floppy_index) + ro])
            floppy_index += 1
        elif kind == 'disk':
            escaped = escape_qemu_value(item['path'])
            ro = ',readonly=on' if item['readonly'] else ''
            fmt = item['format']
            bus = item['bus']
            args.extend(['-drive', 'file=' + escaped + ',format=' + fmt + ',if=none,id=' + drive_id + ro])
            if bus == 'virtio':
                args.extend(['-device', 'virtio-blk-pci,drive=' + drive_id])
            elif bus == 'sata':
                target_bus = alloc_sata_bus() if machine == 'q35' else alloc_pc_sata_bus()
                args.extend(['-device', 'ide-hd,drive=' + drive_id + ',bus=' + target_bus + ',unit=0'])
            else:  # ide
                if machine == 'q35':
                    args.extend(['-device', 'ide-hd,drive=' + drive_id + ',bus=' + alloc_sata_bus() + ',unit=0'])
                elif free_ide:
                    slot = free_ide.pop(0)
                    args.extend(['-device', 'ide-hd,drive=' + drive_id + ',bus=ide.' + str(slot // 2) + ',unit=' + str(slot % 2)])
                else:
                    raise ValueError('На шине IDE (pc) нет свободных слотов для дополнительного диска.')

    if data.get('windows_autounattend'):
        iso_path = autounattend_iso or 'autounattend.iso'
        escaped = escape_qemu_value(iso_path)
        drive_id = 'qemum-autounattend'
        args.extend(['-drive', 'file=' + escaped + ',media=cdrom,readonly=on,if=none,id=' + drive_id])
        if machine == 'q35':
            args.extend(['-device', 'ide-cd,drive=' + drive_id + ',bus=' + alloc_sata_bus() + ',unit=0'])
        elif free_ide:
            slot = free_ide.pop(0)
            args.extend(['-device', 'ide-cd,drive=' + drive_id + ',bus=ide.' + str(slot // 2) + ',unit=' + str(slot % 2)])
        else:
            args.extend(['-device', 'ide-cd,drive=' + drive_id + ',bus=' + alloc_pc_sata_bus() + ',unit=0'])

    return args

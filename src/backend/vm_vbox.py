"""Read-only VirtualBox discovery. Resolve only the machine's live attachments."""
from vm_transfer_io import readers
import ctypes
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import uuid
import xml.etree.ElementTree as ET

from vm_storage import safe_file


def local(path, suffix):
    if (not path.is_absolute() or path.suffix.lower() != suffix or
            os.name == 'nt' and (not re.fullmatch('[A-Za-z]:', path.drive) or ':' in str(path)[2:]
                                or ctypes.windll.kernel32.GetDriveTypeW(str(path.anchor)) != 3)):
        raise ValueError('Нужен локальный файл ' + suffix)
    safe_file(path)
    if not path.is_file():
        raise ValueError('Нет файла цепочки: ' + str(path))
    return path


def stamp(path):
    s = path.stat()
    return s.st_dev, s.st_ino, s.st_size, s.st_mtime_ns


def uid(text):
    return str(uuid.UUID(str(text)))


def header(path):
    local(path, '.vdi')
    with path.open('rb') as f:
        h = f.read(456)
    if len(h) != 456 or struct.unpack_from('<II', h, 64) != (0xbeda107f, 0x10001):
        raise ValueError('Поддерживается VDI 1.1.')
    kind = struct.unpack_from('<I', h, 76)[0]
    size = struct.unpack_from('<Q', h, 368)[0]
    ident, changed, parent, prior = [uuid.UUID(bytes_le=h[i:i+16]) for i in range(392, 456, 16)]
    if not ident.int or kind not in (1, 2, 4) or not 0 < size <= 16*1024**4 or (kind == 4) != bool(parent.int):
        raise ValueError('Некорректный тип, размер или родитель VDI.')
    return dict(path=path, id=str(ident), size=size, changed=str(changed), parent=str(parent) if parent.int else None,
                prior=str(prior), stamp=stamp(path))


def attachments(machine, folder, exported=None):
    registry = {}
    def add(node, parent=None, depth=0):
        key = uid(node.get('uuid'))
        if key in registry or depth >= 64 or len(registry) >= 4096:
            raise ValueError('Повтор UUID или слишком большая цепочка.')
        registry[key] = (node, parent)
        for child in node.findall('HardDisk'):
            add(child, key, depth+1)
    for root in machine.findall('MediaRegistry/HardDisks/HardDisk'):
        add(root)
    controllers = machine.findall('StorageControllers/StorageController') + machine.findall('Hardware/StorageControllers/StorageController')
    disks = []
    for ctl in controllers:
        for device in ctl.findall('AttachedDevice'):
            if device.get('type') in ('DVD','Floppy'):
                continue
            if device.get('type') != 'HardDisk' or ctl.get('type') not in ('AHCI','PIIX3','PIIX4','ICH6'):
                raise ValueError('Поддерживаются только SATA AHCI и IDE PIIX/ICH6.')
            ref = device.find('Image')
            if ref is None:
                raise ValueError('Нет ссылки на активный диск.')
            key = uid(ref.get('uuid'))
            chain = []
            if exported is not None:
                if key not in exported:
                    raise ValueError('UUID диска не найден в OVF или уже подключён.')
                chain.append(exported.pop(key))
                key = None
            while key:
                if key not in registry:
                    raise ValueError('Не найден активный диск или родитель: ' + key)
                node, parent = registry[key]
                if not chain and node.find('HardDisk') is not None:
                    raise ValueError('Подключён родительский диск с дочерними слоями. Нужна полная копия активного состояния.')
                if (node.get('format','').upper() != 'VDI' or node.get('type','Normal').lower() != 'normal'
                        or node.find('Property') is not None):
                    raise ValueError('Нужен обычный VDI без свойств шифрования VirtualBox.')
                path = folder / node.get('location','')
                layer = header(path)
                if layer['id'] != key or layer['parent'] != parent:
                    raise ValueError('UUID диска или родителя отличается от реестра.')
                if chain and (chain[-1]['prior'] != layer['changed'] or chain[-1]['size'] != layer['size']):
                    raise ValueError('Версия родителя или размер диска не совпадает.')
                chain.append(layer)
                key = parent
            bus = 'sata' if ctl.get('type') == 'AHCI' else 'ide'
            port, unit = int(device.get('port','0')), int(device.get('device','0'))
            if not (0 <= port < (6 if bus == 'sata' else 2) and 0 <= unit <= (0 if bus == 'sata' else 1)):
                raise ValueError('Порт контроллера не поддерживается.')
            disks.append(dict(bus=bus, model=ctl.get('type'), controller=ctl.get('name',''), port=port, unit=unit, chain=chain))
    if not 1 <= len(disks) <= 2 or len({(d['bus'],d['controller']) for d in disks}) != 1:
        raise ValueError('Нужны один или два диска одного контроллера SATA или IDE.')
    if len({(d['port'],d['unit']) for d in disks}) != len(disks):
        raise ValueError('Повтор порта диска.')
    return sorted(disks, key=lambda d:(d['port'],d['unit']))


def parse(path, standalone='bios-sata'):
    if path.suffix.lower() in ('.ovf', '.ova'):
        from vm_ovf import parse as appliance
        return appliance(path)
    if path.suffix.lower() == '.vdi':
        disk = header(path)
        if disk['parent']:
            raise ValueError('Дочерний VDI требует .vbox со всей цепочкой.')
        if standalone not in ('bios-sata','bios-ide','efi-sata'):
            raise ValueError('Укажи прошивку и контроллер одиночного VDI.')
        firmware, bus = standalone.split('-')
        return dict(cores=2, ram_mb=2048, firmware=firmware, os='неизвестна', macs=[], networks=[],
                    disks=[dict(bus=bus, model=bus, controller='', port=0, unit=0, chain=[disk])])
    local(path, '.vbox')
    with path.open('rb') as f:
        raw = f.read(4*1024**2+1)
    if len(raw) > 4*1024**2 or b'\0' in raw or b'<!' in re.sub(b'<!--.*?-->', b'', raw, flags=re.S):
        raise ValueError('Требуется XML UTF-8 до 4 МиБ без DTD.')
    root = ET.fromstring(raw.decode('utf-8-sig'))
    for element in root.iter():
        element.tag = element.tag.split('}')[-1]
    if root.tag != 'VirtualBox' or len(root.findall('Machine')) != 1:
        raise ValueError('В .vbox ожидается одна машина.')
    return machine_info(root.find('Machine'),path.parent)


def machine_info(m, folder, exported=None):
    hw = m.find('Hardware')
    if hw is None or m.get('stateFile') or m.get('aborted','false').lower() == 'true' or m.get('state','poweroff').lower() not in ('poweroff','poweredoff'):
        raise ValueError('Нужна штатно выключенная ВМ без сохранённого состояния.')
    if m.find('Platform') is not None and m.find('Platform').get('architecture','x86').lower() != 'x86':
        raise ValueError('Поддерживается только x86.')
    cpu, memory = hw.find('CPU'), hw.find('Memory')
    if cpu is None:
        cpu = m.find('Platform/x86/CPU')
    cores = int(cpu.get('count','1')) if cpu is not None else 1
    ram = int(memory.get('RAMSize','0')) if memory is not None else 0
    if not 1 <= cores <= 256 or not 1 <= ram <= 1048576:
        raise ValueError('Проверь CPU и RAM в .vbox.')
    fw = hw.find('Firmware')
    if fw is None:
        fw = m.find('Platform/Firmware')
    firmware = fw.get('type','BIOS').lower() if fw is not None else 'bios'
    if firmware not in ('efi','efi64','bios') or hw.find('.//SecureBoot') is not None or (
            fw is not None and fw.get('secureBoot','false').lower() in ('true','1')):
        raise ValueError('Поддерживаются BIOS и обычный EFI x64 без Secure Boot.')
    macs, networks = [], []
    for card in hw.findall('Network/Adapter'):
        if card.get('enabled','false').lower() not in ('true','1'):
            continue
        macs.append(card.get('MACAddress','').lower())
        networks.append(next((c.tag for c in card if c.tag not in ('DisabledModes','NATNetworkSettings')), 'нет'))
    return dict(machine=uid(m.get('uuid')), os=m.get('OSType','неизвестна'), cores=cores, ram_mb=ram,
                firmware='bios' if firmware == 'bios' else 'efi', macs=macs, networks=networks,
                disks=attachments(m,folder,exported))


def vbox_exe():
    found = shutil.which('VBoxManage.exe') or shutil.which('VBoxManage')
    if found:
        return found
    path = Path(os.environ.get('ProgramFiles',r'C:\Program Files'))/'Oracle'/'VirtualBox'/'VBoxManage.exe'
    return str(path) if path.is_file() else None


def state(info, source, exe):
    chained = any(len(d['chain']) > 1 for d in info['disks'])
    if 'machine' not in info or not exe:
        if chained:
            raise ValueError('Нужен VBoxManage. Или создай полную копию текущего состояния выключенной ВМ в VirtualBox и выбери её VDI.')
        return False
    result = subprocess.run([exe,'showvminfo',info['machine'],'--machinereadable'],capture_output=True,
                            timeout=12,creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
    if result.returncode:
        if chained:
            raise ValueError('Для цепочки зарегистрируй исходную ВМ в VirtualBox или выбери полную копию текущего состояния.')
        return False
    values = {}
    for line in result.stdout.decode('utf-8').splitlines():
        key, _, value = line.partition('=')
        values[key.strip('"')] = value.strip('"').replace('\\\\','\\')
    if values.get('VMState') != 'poweroff' or Path(values.get('CfgFile','')).resolve() != source.resolve():
        raise ValueError('Проверь путь и полностью выключи ВМ в VirtualBox. Пауза и сохранённое состояние не подходят.')
    for d in info['disks']:
        tail = '-{}-{}'.format(d['port'],d['unit'])
        location = values.get(d['controller']+tail,'')
        current = values.get(d['controller']+'-ImageUUID'+tail,'')
        active = d['chain'][0]
        if not current or uid(current) != active['id'] or Path(location).resolve() != active['path'].resolve():
            raise ValueError('Активный диск VirtualBox отличается от .vbox. Обнови конфигурацию.')
    return True

"""Limited VirtualBox OVF and plain OVA. Never use archive names for output."""
import hashlib
import os
import re
import struct
import tarfile
import xml.etree.ElementTree as ET

from vm_vbox import local, uid, machine_info

LIMIT = 16 * 1024**4
XML = 4 * 1024**2
OVF = '{http://schemas.dmtf.org/ovf/envelope/1/}'
VBOX = '{http://www.virtualbox.org/ovf/machine}'


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def filename(name):
    require(re.fullmatch(r'[\w -][\w .()-]{0,180}\.(ovf|mf|vmdk)', name, re.I)
            and name.split('.')[0].strip().upper() not in
            {'CON','PRN','AUX','NUL', *('COM%d'%i for i in range(10)), *('LPT%d'%i for i in range(10))},
            'Нужны простые имена OVF, MF и VMDK без каталогов.')
    return name


def entry(path):
    local(path, path.suffix.lower())
    return path, 0, path.stat().st_size


def index(source):
    local(source, '.ova')
    total = source.stat().st_size
    members = {}
    with source.open('rb') as f:
        while True:
            header = f.read(512)
            if header == bytes(512):
                require(512 <= total-f.tell() <= 1024**2 and not any(f.read(1024**2)),
                        'Неверное завершение TAR.')
                break
            try:
                item = tarfile.TarInfo.frombuf(header, 'utf8', 'strict')
            except tarfile.HeaderError as exc:
                raise ValueError('Ожидается несжатый OVA (TAR).') from exc
            name = filename(item.name)
            require(item.type in (b'0', b'\0') and not item.linkname and len(members)<4
                    and name.casefold() not in {k.casefold() for k in members}
                    and 0 < item.size <= LIMIT and f.tell()+item.size <= total,
                    'Недопустимый размер, повтор, ссылка или тип записи OVA.')
            members[name] = source, f.tell(), item.size
            f.seek((item.size+511)//512*512, 1)
    return members


def read(item, limit):
    path, offset, length = item
    require(0 < length <= limit, 'Превышен размер OVF или манифеста.')
    with path.open('rb') as f:
        f.seek(offset)
        data = f.read(length)
    require(len(data)==length, 'Неполный файл экспорта.')
    return data


def checksums(blob, expected):
    result = {}
    for line in blob.decode('utf-8-sig').splitlines():
        if not line.strip():
            continue
        match = re.fullmatch(r'(SHA1|SHA256|SHA512)\s*\((.+)\)\s*=\s*([0-9a-f]+)\s*',line,re.I)
        require(match, 'Неизвестная строка манифеста OVF.')
        algo, name, value = match.groups()
        require(name not in result and len(value)==hashlib.new(algo.lower()).digest_size*2,
                'Повтор или неверный размер хеша.')
        result[name] = (algo.lower(),value.lower())
    require(set(result)==expected, 'Манифест должен покрывать OVF и все диски.')
    return result


def parse(source):
    packed = source.suffix.lower()=='.ova'
    entries = index(source) if packed else {filename(source.name):entry(source)}
    descriptors = [n for n in entries if n.lower().endswith('.ovf')]
    require(len(descriptors)==1, 'Нужен один дескриптор OVF.')
    desc = descriptors[0]
    mf = desc[:-4]+'.mf'
    raw = read(entries[desc], XML)
    require(b'\x00' not in raw and b'<!' not in re.sub(b'<!--.*?-->',b'',raw,flags=re.S),
            'Ожидается UTF-8 без DTD.')
    root = ET.fromstring(raw.decode('utf-8-sig'))
    require(root.tag==OVF+'Envelope' and len(root.findall(OVF+'VirtualSystem'))==1
            and root.find(OVF+'VirtualSystemCollection') is None, 'Нужен OVF 1.x для одной ВМ.')
    machines = root.findall(OVF+'VirtualSystem/'+VBOX+'Machine')
    require(len(machines)==1, 'Требуется расширение VirtualBox Machine.')
    refs = {}
    for node in root.findall(OVF+'References/'+OVF+'File'):
        key = node.get(OVF+'id')
        name = filename(node.get(OVF+'href',''))
        require(key and key not in refs and name.lower().endswith('.vmdk') and len(refs)<2
                and name.casefold() not in {n.casefold() for n in refs.values()}
                and not node.get(OVF+'compression') and not node.get(OVF+'chunkSize'),
                'Поддерживаются только один или два отдельных VMDK.')
        if not packed:
            entries[name] = entry(source.with_name(name))
        require(name in entries and 0 < entries[name][2] <= LIMIT
                and int(node.get(OVF+'size',entries[name][2]))==entries[name][2], 'Проверь размер '+name)
        refs[key] = name
    if not packed and os.path.lexists(source.with_name(mf)):
        entries[mf] = entry(source.with_name(mf))
    expected = {desc, *refs.values()}
    require(set(entries)-{mf}==expected, 'Лишние файлы экспорта.')
    sums = {}
    if mf in entries:
        sums = checksums(read(entries[mf],65536),expected)
        algo, value = sums[desc]
        require(hashlib.new(algo,raw).hexdigest()==value, 'Не совпадает хеш OVF.')
    layers = {}
    for node in root.findall(OVF+'DiskSection/'+OVF+'Disk'):
        key = uid(node.get(VBOX+'uuid'))
        name = refs.pop(node.get(OVF+'fileRef'),None)
        size = int(node.get(OVF+'capacity','0'))
        require(name and key not in layers and 0<size<=LIMIT and size%512==0
                and not node.get(OVF+'parentRef') and node.get(OVF+'capacityAllocationUnits','byte')=='byte'
                and node.get(OVF+'format','').lower().endswith('#streamoptimized'),
                'Поддерживается автономный streamOptimized VMDK с размером в байтах.')
        path, offset, length = entries[name]
        layers[key] = dict(path=path,offset=offset,length=length,size=size,id=key,
                           member=name,checksum=sums.get(name))
    require(not refs, 'Неполный список дисков OVF.')
    machine = machines[0]
    for node in machine.iter():
        node.tag = node.tag.split('}')[-1]
    result = machine_info(machine,source.parent,layers)
    require(not layers, 'Не все диски подключены к VirtualBox Machine.')
    result.pop('machine')
    result.update(descriptor=desc,manifest=mf if sums else None,inputs=sorted({v[0] for v in entries.values()}))
    return result


def validate_vmdk(path, size):
    with path.open('rb') as f:
        header = f.read(512)
        require(len(header)==512 and header[:4]==b'KDMV', 'Нужен единый sparse VMDK.')
        capacity, grain, offset, sectors = struct.unpack_from('<QQQQ',header,12)
        require(capacity*512==size and offset==1 and 1<=sectors<=128, 'Неверная геометрия VMDK.')
        desc = f.read(sectors*512).rstrip(b'\0').decode('utf-8')
    lines = [s.strip() for s in desc.splitlines() if s.strip() and not s.strip().startswith('#')]
    extents = [s for s in lines if '=' not in s]
    require(len(extents)==1 and re.fullmatch(r'RW\s+%d\s+SPARSE\s+"[\w .()-]+"' % capacity,extents[0])
            and all(s in extents or re.fullmatch(r'(?:version|encoding|CID|parentCID|createType|ddb\.[\w.]+)\s*=\s*[^=\x00]+',s)
                    for s in lines)
            and [s.replace(' ','') for s in lines if s.startswith('parentCID')]==['parentCID=ffffffff']
            and [s.replace(' ','') for s in lines if s.startswith('createType')]==['createType="streamOptimized"'],
            'VMDK с родителем или нестандартными сегментами не поддерживается.')


def stage(layer, dest, progress, checkpoint):
    checksum = layer['checksum']
    h = hashlib.new(checksum[0]) if checksum else None
    length = layer['length']
    with layer['path'].open('rb') as src, dest.open('xb') as out:
        src.seek(layer['offset'])
        done = 0
        while done < length:
            checkpoint()
            chunk = src.read(min(4*1024**2,length-done))
            require(chunk, 'Неполный диск '+layer['member'])
            out.write(chunk)
            if h:
                h.update(chunk)
            done += len(chunk)
            progress('Копирование '+layer['member'],done,length)
    require(not h or h.hexdigest()==checksum[1], 'Не совпадает хеш '+layer['member'])
    validate_vmdk(dest,layer['size'])

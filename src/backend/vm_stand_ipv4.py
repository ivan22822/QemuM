"""IPv4 configuration for flat switch networks and individual VLAN segments."""
from dataclasses import dataclass
from ipaddress import IPv4Address, IPv4Network
import re
import uuid


@dataclass(frozen=True)
class DhcpScope:
    network: IPv4Network
    server: IPv4Address
    first: IPv4Address
    last: IPv4Address
    reservations: tuple[tuple[str, IPv4Address], ...]

    @property
    def excluded(self) -> frozenset[IPv4Address]:
        return frozenset(address for _, address in self.reservations) | {self.server}


def parse_address(value):
    if not isinstance(value, str):
        raise ValueError('Ожидается адрес IPv4.')
    return IPv4Address(value)


def parse_ipv4(config):
    if not isinstance(config, dict):
        raise ValueError('Некорректные настройки IPv4.')
    mode = config.get('mode')
    if mode == 'manual' and set(config) == {'mode'}:
        return None

    fields = {'mode', 'subnet', 'server', 'pool_start', 'pool_end'}
    if mode == 'dhcp-reserved':
        fields.add('reservations')
    if mode not in ('dhcp', 'dhcp-reserved') or set(config) != fields:
        raise ValueError('Некорректный режим или состав настроек DHCPv4.')

    subnet = config['subnet']
    if not isinstance(subnet, str) or not re.fullmatch(r'[0-9.]+/[0-9]{1,2}', subnet):
        raise ValueError('Укажи подсеть IPv4 в формате CIDR.')
    network = IPv4Network(subnet)
    if network.prefixlen > 30 or any(network.overlaps(IPv4Network(block)) for block in
                                    ('0.0.0.0/8', '127.0.0.0/8', '169.254.0.0/16', '224.0.0.0/3')):
        raise ValueError('Для DHCPv4 нужна подсеть с адресами для службы и клиентов.')
    server, first, last = (parse_address(config[field]) for field in ('server', 'pool_start', 'pool_end'))
    if not network.network_address < first <= last < network.broadcast_address:
        raise ValueError('Пул DHCPv4 должен лежать в подсети между адресом сети и broadcast.')
    if not network.network_address < server < network.broadcast_address:
        raise ValueError('Адрес службы DHCPv4 должен быть адресом узла в подсети.')

    rows = config.get('reservations', [])
    if not isinstance(rows, list) or len(rows) > 1024:
        raise ValueError('Допускается до 1024 резервирований DHCPv4 на подсеть.')
    reservations = {}
    addresses = {server}
    for row in rows:
        if not isinstance(row, dict) or set(row) != {'mac', 'ip'}:
            raise ValueError('Резервирование DHCPv4 должно содержать MAC и IP.')
        mac, address = row['mac'], parse_address(row['ip'])
        if (not isinstance(mac, str) or not re.fullmatch(r'(?:[0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2}', mac)
                or int(mac[:2], 16) & 1 or mac == '00:00:00:00:00:00'):
            raise ValueError('Укажи индивидуальный MAC для резервирования.')
        mac = mac.lower()
        if mac in reservations or address in addresses:
            raise ValueError('Адрес или MAC резервирования уже используется в этой сети.')
        if not network.network_address < address < network.broadcast_address:
            raise ValueError('Резервирование должно указывать на адрес узла в подсети.')
        reservations[mac] = address
        addresses.add(address)

    if sum(first <= address <= last for address in addresses) == int(last) - int(first) + 1:
        raise ValueError('В пуле DHCPv4 нет свободных адресов для динамической выдачи.')
    return DhcpScope(network, server, first, last, tuple(reservations.items()))


def validate_scopes(row):
    active = []
    for group in row.get('switches', []):
        segments = group.get('segments')
        if 'ipv4' in group and segments is not None:
            raise ValueError('Для управляемого коммутатора IPv4 задаётся отдельно для каждого VLAN.')
        for area in segments if segments is not None else (group,):
            if 'ipv4' not in area:
                continue
            if row['schema_version'] < 6:
                raise ValueError('Для настроек IPv4 нужна схема стенда 6.')
            scope = parse_ipv4(area['ipv4'])
            if scope is not None:
                label = group['name'] + ' / ' + area['name'] if area is not group else group['name']
                active.append((scope.network, label))

    active.sort(key=lambda item: int(item[0].network_address))
    for (left, left_name), (right, right_name) in zip(active, active[1:]):
        if left.overlaps(right):
            raise ValueError(f'Подсети IPv4 пересекаются: {left_name} ({left}) и {right_name} ({right}).')


def switch_dhcp_config(stand, group):
    areas = group.get('segments')
    scopes = []
    for area in areas if areas is not None else (group,):
        scope = parse_ipv4(area['ipv4']) if 'ipv4' in area else None
        if scope is not None:
            scopes.append(dict(vlan=area['vlan'] if areas is not None else 0,
                               prefix=scope.network.prefixlen, server=str(scope.server),
                               first=str(scope.first), last=str(scope.last),
                               reservations={mac: str(ip) for mac, ip in scope.reservations}))
    if scopes:
        identity = uuid.uuid5(uuid.UUID(hex=stand), group['id']).hex
        return dict(identity=identity, scopes=scopes)
    return None

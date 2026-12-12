from copy import deepcopy
from ipaddress import IPv4Address
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'src' / 'backend'))
from vm_stand_ipv4 import parse_ipv4
from vm_stand_plan import switch_vlan_ports, upgrade
from vm_stands import Store, create, validate


def settings(**overrides):
    return dict({'mode': 'dhcp', 'subnet': '10.24.0.0/24', 'server': '10.24.0.1',
                 'pool_start': '10.24.0.1', 'pool_end': '10.24.0.100'}, **overrides)


def stand():
    row = upgrade(create('IPv4 fixture', ['alpha', 'beta']))
    ends = [dict(vm=name, nic='lan') for name in row['members']]
    row.update(schema_version=6, multicast=[], switches=[dict(id='a' * 32, name='LAN', members=ends)])
    return row


class StandIpv4Tests(unittest.TestCase):
    def test_existing_flat_stand_roundtrips_without_rewrite(self):
        row = stand()
        row['schema_version'] = 4
        with tempfile.TemporaryDirectory() as folder:
            store = Store(Path(folder).resolve())
            saved = store.save(row, 0)
            self.assertEqual(store.list()['schema_version'], 6)
            self.assertEqual(store.read(row['id']), saved)
            self.assertEqual(saved['schema_version'], 4)
            self.assertNotIn('ipv4', saved['switches'][0])

            saved['schema_version'] = 6
            saved['switches'][0]['ipv4'] = settings()
            updated = store.save(saved, 1)
            self.assertEqual(store.read(row['id']), updated)
            self.assertEqual(updated['switches'][0]['ipv4'], settings())

    def test_ipv4_requires_schema_six(self):
        row = stand()
        row['schema_version'] = 4
        row['switches'][0]['ipv4'] = settings()
        with self.assertRaisesRegex(ValueError, '6'):
            validate(row)

    def test_per_vlan_scope_leaves_vlan_policy_intact(self):
        row = stand()
        lan = row['switches'][0]
        lan['segments'] = [dict(id='b' * 32, name='One', vlan=10, ipv4=settings()),
                           dict(id='c' * 32, name='Two', vlan=20, ipv4={'mode': 'manual'})]
        for end, segment in zip(lan['members'], lan['segments']):
            end.update(mode='access', segments=[segment['id']])
        self.assertEqual(validate(row), row)
        self.assertEqual(switch_vlan_ports(lan), 'a10;a20')
        lan['ipv4'] = settings()
        with self.assertRaisesRegex(ValueError, 'VLAN'):
            validate(row)

    def test_overlapping_subnets_in_same_stand_are_rejected(self):
        row = stand()
        lan = row['switches'][0]
        lan['segments'] = [
            dict(id='b' * 32, name='One', vlan=10, ipv4=settings()),
            dict(id='c' * 32, name='Two', vlan=20, ipv4=settings(subnet='10.24.0.0/25')),
        ]
        for end, segment in zip(lan['members'], lan['segments']):
            end.update(mode='access', segments=[segment['id']])
        with self.assertRaisesRegex(ValueError, '10.24.0.0/25'):
            validate(row)
        lan['segments'][1]['ipv4'] = settings(subnet='10.24.1.0/25', server='10.24.1.1',
                                             pool_start='10.24.1.2', pool_end='10.24.1.50')
        self.assertEqual(validate(row), row)

    def test_reservations_in_and_out_of_pool(self):
        scope = parse_ipv4(settings(mode='dhcp-reserved', reservations=[
            dict(mac='02:00:00:00:00:AB', ip='10.24.0.20'),
            dict(mac='02:00:00:00:00:CD', ip='10.24.0.101'),
        ]))
        self.assertEqual(scope.reservations[0][0], '02:00:00:00:00:ab')
        self.assertEqual(scope.excluded, set(map(IPv4Address, ('10.24.0.1', '10.24.0.20', '10.24.0.101'))))

    def test_invalid_scope_does_not_replace_saved_definition(self):
        with tempfile.TemporaryDirectory() as folder:
            store = Store(Path(folder).resolve())
            saved = store.save(stand(), 0)
            invalid = deepcopy(saved)
            invalid['switches'][0]['ipv4'] = settings(pool_end='10.24.0.255')
            with self.assertRaises(ValueError):
                store.save(invalid, 1)
            self.assertEqual(store.read(saved['id']), saved)

    def test_bad_pool_and_reservations(self):
        reserved = settings(mode='dhcp-reserved', reservations=[dict(mac='02:00:00:00:00:ab', ip='10.24.0.25')])
        bad = [
            settings(subnet='10.24.0.8/24'), settings(subnet='10.24.0.0/31'),
            settings(pool_start='10.24.0.0'), settings(pool_end='10.25.0.100'),
            settings(server='10.24.0.255'), settings(server=42),
            settings(pool_end='10.24.0.1'), settings(pool_start='10.24.0.101'),
            settings(mode='manual'), settings(mode='dhcp-reserved'),
        ]
        for mac, ip in [('02:00:00:00:00:AB', '10.24.0.26'), ('02:00:00:00:00:cd', '10.24.0.25'),
                        ('03:00:00:00:00:cd', '10.24.0.26'), ('02:00:00:00:00:cd', '10.24.0.1'),
                        ('02:00:00:00:00:cd', '10.25.0.26')]:
            row = deepcopy(reserved)
            row['reservations'].append(dict(mac=mac, ip=ip))
            bad.append(row)
        for row in bad:
            with self.subTest(row=row), self.assertRaises(ValueError):
                parse_ipv4(row)


if __name__ == '__main__':
    unittest.main()

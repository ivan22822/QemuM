"""Unit tests for extra media, ISO9660+Joliet/autounattend, WHPX Windows profile and safe reboot."""
import json
from pathlib import Path
import socket
import struct
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'src' / 'backend'))

import vm
import vm_backend
import vm_media
import vm_profiles
import vm_snapshots
import vm_storage


class WindowsDriversMediaTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='qemum-media-test-')
        self.root = Path(self.temp.name)
        self.old_root = vm.ROOT
        vm.ROOT = self.root / 'machines'
        vm.ROOT.mkdir(parents=True, exist_ok=True)
        self.disk = self.root / 'win11.qcow2'
        self.disk.write_bytes(b'QFI\xfb' + b'\x00' * 128)
        self.iso = self.root / 'win11.iso'
        self.iso.write_bytes(b'\x00' * 4096)
        self.virtio = self.root / 'virtio-win.iso'
        self.virtio.write_bytes(b'\x00' * 4096)
        self.floppy = self.root / 'drivers.img'
        self.floppy.write_bytes(b'\x00' * 4096)
        self.extra_disk = self.root / 'data.qcow2'
        self.extra_disk.write_bytes(b'QFI\xfb' + b'\x00' * 128)
        self.drv_dir = self.root / 'drv_folder'
        (self.drv_dir / 'viostor' / 'w11' / 'amd64').mkdir(parents=True)
        (self.drv_dir / 'viostor' / 'w11' / 'amd64' / 'viostor.inf').write_text('[Version]\nSignature="$Windows NT$"\n', encoding='utf-8')
        (self.drv_dir / 'readme тест.txt').write_text('hello drivers', encoding='utf-8')

    def tearDown(self):
        vm.ROOT = self.old_root
        self.temp.cleanup()

    def base_data(self, **overrides):
        data = dict(
            label='Win11',
            disk_path=str(self.disk),
            disk_format='qcow2',
            disk_bus='virtio',
            iso_path=str(self.iso),
            ram_mb=4096,
            cores=4,
            vga='std',
            screen_width=1920,
            screen_height=1080,
            launch_profile='whpx-windows',
            extra_args=[],
        )
        data.update(overrides)
        return data

    def test_q35_sata_and_extra_cdrom_never_collide_with_cdrom_port_2(self):
        data = self.base_data(
            disk_bus='sata',
            extra_media=[
                {'kind': 'iso', 'path': str(self.virtio), 'readonly': True},
                {'kind': 'disk', 'path': str(self.extra_disk), 'readonly': False, 'bus': 'sata'},
                {'kind': 'floppy', 'path': str(self.floppy), 'readonly': True},
            ],
        )
        args = vm.build_args('win11', data, boot='iso', accelerator='whpx-windows')
        joined = ' '.join(args)
        self.assertIn('bus=ide.0,unit=0', joined)  # primary SATA disk
        self.assertIn('-cdrom ' + str(self.iso), joined)  # primary ISO occupies ide.2
        self.assertNotIn('bus=ide.2,unit=0', joined)  # extra media MUST NOT touch ide.2
        self.assertIn('ide-cd,drive=qemum-media0,bus=ide.3,unit=0', joined)  # extra CD after ide.2
        self.assertIn('ide-hd,drive=qemum-media1,bus=ide.4,unit=0', joined)
        self.assertIn('if=floppy,index=0,readonly=on', joined)
        self.assertIn('readonly=on', joined)

    def test_pc_ide_slots_and_ahci_overflow_never_collide(self):
        iso2 = self.root / 'extra2.iso'
        iso2.write_bytes(b'\x00' * 2048)
        data = self.base_data(
            disk_bus='ide',
            extra_media=[
                {'kind': 'iso', 'path': str(self.virtio)},
                {'kind': 'iso', 'path': str(iso2)},
                {'kind': 'disk', 'path': str(self.extra_disk), 'bus': 'sata', 'readonly': True},
            ],
        )
        args = vm.build_args('win11', data, boot='iso', accelerator='tcg')
        self.assertIn('-machine', args)
        self.assertEqual(args[args.index('-machine') + 1], 'pc')
        joined = ' '.join(args)
        self.assertIn('ide-cd,drive=qemum-media0,bus=ide.1,unit=1', joined)  # index 3 (after -cdrom at index 2)
        self.assertIn('ide-cd,drive=qemum-media1,bus=ide.0,unit=1', joined)  # index 1
        self.assertIn('-device ahci,id=qemum-ahci0', joined)
        self.assertIn('ide-hd,drive=qemum-media2,bus=qemum-ahci0.0,unit=0', joined)

    def test_comma_escaping_and_conflict_validation(self):
        comma_iso = self.root / 'win,virtio,v1.iso'
        comma_iso.write_bytes(b'\x00' * 2048)
        data = self.base_data(extra_media=[{'kind': 'iso', 'path': str(comma_iso)}])
        args = vm.build_args('win11', data, boot='disk', accelerator='tcg')
        self.assertTrue(any('win,,virtio,,v1.iso' in a for a in args))

        # Conflict with manual -fda
        conflict = self.base_data(
            extra_media=[{'kind': 'floppy', 'path': str(self.floppy)}],
            extra_args=['-fda', str(self.floppy)],
        )
        with self.assertRaises(ValueError):
            vm.build_args('win11', conflict, boot='disk', accelerator='tcg')

        # Duplicate path rejected
        dup = self.base_data(extra_media=[{'kind': 'iso', 'path': str(self.virtio)}, {'kind': 'iso', 'path': str(self.virtio)}])
        with self.assertRaises(ValueError):
            vm_media.normalize_extra_media(dup)

        # More than 2 floppies rejected
        f2 = self.root / 'f2.img'; f2.write_bytes(b'\x00' * 1024)
        f3 = self.root / 'f3.img'; f3.write_bytes(b'\x00' * 1024)
        too_many_floppies = self.base_data(extra_media=[
            {'kind': 'floppy', 'path': str(self.floppy)},
            {'kind': 'floppy', 'path': str(f2)},
            {'kind': 'floppy', 'path': str(f3)},
        ])
        with self.assertRaises(ValueError):
            vm_media.normalize_extra_media(too_many_floppies)

    def test_shared_readonly_media_does_not_block_second_vm_while_rw_disk_does(self):
        data_ro = self.base_data(extra_media=[
            {'kind': 'iso', 'path': str(self.virtio), 'readonly': True},
            {'kind': 'disk', 'path': str(self.extra_disk), 'readonly': True, 'bus': 'virtio'},
            {'kind': 'folder', 'path': str(self.drv_dir)},
        ])
        refs_ro = vm_storage.media(data_ro)
        # Another VM is running using virtio-win.iso and extra_disk (RO)
        fake_procs = [{'ProcessId': 1234, 'CommandLine': f'qemu-system-x86_64.exe -name othervm -drive file={self.virtio},readonly=on -drive file={self.extra_disk},readonly=on'}]
        # Must NOT raise for RO shared media!
        vm_storage.assert_stopped('win11', refs_ro, lambda: (_ for _ in ()).throw(ConnectionRefusedError()), lambda: fake_procs)
        # configured_disks must exclude RO extra_disk, ISO, and folder
        disks = vm_snapshots.configured_disks(data_ro)
        self.assertEqual(disks, [self.disk])

        # Now make extra_disk RW -> MUST block when another QEMU holds it!
        data_rw = self.base_data(extra_media=[
            {'kind': 'disk', 'path': str(self.extra_disk), 'readonly': False, 'bus': 'virtio'},
        ])
        refs_rw = vm_storage.media(data_rw)
        with self.assertRaises(ValueError):
            vm_storage.assert_stopped('win11', refs_rw, lambda: (_ for _ in ()).throw(ConnectionRefusedError()), lambda: fake_procs)
        self.assertEqual(set(vm_snapshots.configured_disks(data_rw)), {self.disk, self.extra_disk})

    def test_autounattend_xml_is_minimal_and_iso9660_joliet_is_valid(self):
        xml = vm_media.build_autounattend_xml()
        self.assertIn('Microsoft-Windows-PnpCustomizationsWinPE', xml)
        self.assertIn(r'viostor\w11\amd64', xml)
        self.assertIn(r'viostor\w10\amd64', xml)
        self.assertIn('FirstLogonCommands', xml)
        self.assertIn('virtio-win-guest-tools.exe', xml)
        # Must NOT touch language, disk layout, or user accounts
        for forbidden in ('UILanguage', 'DiskConfiguration', 'UserAccounts', 'OOBE', 'ProductKey'):
            self.assertNotIn(forbidden, xml)

        data = self.base_data(
            disk_bus='virtio',
            extra_media=[
                {'kind': 'iso', 'path': str(self.virtio)},
                {'kind': 'folder', 'path': str(self.drv_dir)},
            ],
            windows_autounattend=True,
        )
        runtime = vm_media.prepare_runtime_media(self.root, 'win11', data)
        self.assertIsNotNone(runtime['autounattend'])
        self.assertIn(1, runtime['folders'])

        for iso_file in (Path(runtime['autounattend']), Path(runtime['folders'][1])):
            raw = iso_file.read_bytes()
            self.assertEqual(len(raw) % 2048, 0)
            # PVD at sector 16
            self.assertEqual(raw[16 * 2048:16 * 2048 + 6], b'\x01CD001')
            # SVD (Joliet) at sector 17 with %/E escape sequence
            self.assertEqual(raw[17 * 2048:17 * 2048 + 6], b'\x02CD001')
            self.assertEqual(raw[17 * 2048 + 88:17 * 2048 + 91], b'%/E')
            # Terminator at sector 18
            self.assertEqual(raw[18 * 2048:18 * 2048 + 6], b'\xffCD001')
        self.assertIn(b'Microsoft-Windows-PnpCustomizationsWinPE', Path(runtime['autounattend']).read_bytes())
        self.assertIn(b'Signature="$Windows NT$"', Path(runtime['folders'][1]).read_bytes())

        # Non-ASCII runtime_dir (e.g. "Документы") must fall back to ASCII temp path for UCRT64 QEMU
        cyr_root = self.root / 'Документы' / 'QemuM'
        cyr_root.mkdir(parents=True)
        runtime_cyr = vm_media.prepare_runtime_media(cyr_root, 'win11', data)
        self.assertTrue(all(ord(ch) < 128 for ch in runtime_cyr['autounattend']))
        self.assertTrue(Path(runtime_cyr['autounattend']).is_file())

    def test_autounattend_requires_virtio_and_driver_media(self):
        with self.assertRaises(ValueError):
            vm_media.normalize_extra_media(self.base_data(disk_bus='sata', extra_media=[{'kind': 'iso', 'path': str(self.virtio)}], windows_autounattend=True))
        with self.assertRaises(ValueError):
            vm_media.normalize_extra_media(self.base_data(disk_bus='virtio', extra_media=[], windows_autounattend=True))

    def test_whpx_windows_profile_and_compatibility_warnings(self):
        args = vm_profiles.accelerator_args('whpx-windows')
        self.assertEqual(args, ['-accel', 'whpx,kernel-irqchip=off', '-cpu', 'host,hv_relaxed,hv_vapic,hv_spinlocks=0x1fff,hv_time'])
        warnings = vm_media.windows_compatibility_warnings(self.base_data(disk_bus='sata', launch_profile='whpx', vga='virtio'))
        self.assertTrue(any('kernel-irqchip=off' in w for w in warnings))
        self.assertTrue(any('virtio-vga' in w for w in warnings))
        # Using whpx-windows + std produces no SATA/vga warning
        clean_warnings = vm_media.windows_compatibility_warnings(self.base_data(disk_bus='sata', launch_profile='whpx-windows', vga='std'))
        self.assertEqual(clean_warnings, [])

    def test_backend_media_settings_rpc_and_validate(self):
        service = vm_backend.Service(self.root)
        try:
            initial = service.media_settings_get({})
            self.assertEqual(initial['virtio_win_iso'], '')
            self.assertFalse(initial['exists'])
            self.assertIn('virtio-win.iso', initial['download_url'])

            saved = service.media_settings_set({'virtio_win_iso': str(self.virtio)})
            self.assertEqual(saved['virtio_win_iso'], str(self.virtio))
            self.assertTrue(saved['exists'])
            # Stored in manager-settings.json, separate from VM configs
            settings_file = self.root / 'manager-settings.json'
            self.assertEqual(json.loads(settings_file.read_text(encoding='utf-8'))['virtio_win_iso'], str(self.virtio))

            val = service.media_validate({'data': self.base_data(extra_media=[{'kind': 'iso', 'path': str(self.virtio)}])})
            self.assertTrue(val['ok'])
            self.assertEqual(val['count'], 1)
        finally:
            service.close()

    def test_whpx_safe_reboot_respawns_on_guest_reset_and_ignores_shutdown(self):
        service = vm_backend.Service(self.root)
        try:
            vm.save_new('win11', self.base_data())

            class FakeProc:
                def __init__(self, pid, rc=0):
                    self.pid = pid
                    self.returncode = rc
                    self._done = threading.Event()
                def poll(self):
                    return self.returncode if self._done.is_set() else None
                def wait(self, timeout=None):
                    self._done.wait(timeout)
                    return self.returncode

            def serve_qmp_event(reason, proc):
                srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
                srv.bind(('127.0.0.1', 0))
                port = srv.getsockname()[1]
                srv.listen(1)
                def run():
                    try:
                        conn, _ = srv.accept()
                        conn.sendall(b'{"QMP":{"version":{}}}\r\n')
                        conn.recv(1024)
                        conn.sendall(b'{"return":{}}\r\n')
                        conn.sendall((json.dumps({'event': 'SHUTDOWN', 'data': {'guest': True, 'reason': reason}}) + '\r\n').encode('utf-8'))
                        conn.close()
                    finally:
                        srv.close()
                        proc._done.set()
                threading.Thread(target=run, daemon=True).start()
                return port

            # Case 1: guest-shutdown must NOT respawn
            p_shut = FakeProc(1001, rc=0)
            service.sessions['win11'] = {'process': p_shut, 'log': self.root / 'a.log', 'accelerator': 'whpx-windows'}
            port_shut = serve_qmp_event('guest-shutdown', p_shut)
            with patch('vm_backend.subprocess.Popen') as popen_mock:
                service._watch_whpx_reboot('win11', p_shut, port_shut, 'qemu.exe', 'whpx-windows', 'iso', max_restarts=2, window_seconds=60)
                popen_mock.assert_not_called()

            # Case 2: guest-reset DOES respawn cleanly with boot='disk' (order=c), then stops when next proc shuts down
            p1 = FakeProc(2001, rc=0)
            p2 = FakeProc(2002, rc=0)
            service.sessions['win11'] = {'process': p1, 'log': self.root / 'b.log', 'accelerator': 'whpx-windows'}
            port1 = serve_qmp_event('guest-reset', p1)
            port2 = serve_qmp_event('guest-shutdown', p2)
            spawned_cmds = []

            def fake_popen(cmd, **kwargs):
                spawned_cmds.append(cmd)
                return p2

            with patch.object(service, '_ephemeral_local_port', return_value=port2), patch('vm_backend.subprocess.Popen', side_effect=fake_popen):
                service._watch_whpx_reboot('win11', p1, port1, 'qemu.exe', 'whpx-windows', 'iso', max_restarts=2, window_seconds=60)
            self.assertEqual(len(spawned_cmds), 1)
            self.assertIn('-boot', spawned_cmds[0])
            self.assertEqual(spawned_cmds[0][spawned_cmds[0].index('-boot') + 1], 'order=c')
            self.assertIn('-no-reboot', spawned_cmds[0])
        finally:
            service.close()


if __name__ == '__main__':
    unittest.main()

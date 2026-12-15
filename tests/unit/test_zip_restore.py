"""Private temporary media. Windows leases and image tools are simulated."""
from contextlib import nullcontext
import hashlib
import json
from pathlib import Path
import shutil
import stat
import sys
import tempfile
import time
import unittest
from unittest.mock import patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2]/'src/backend'))
import vm
import vm_zip_restore as restore
from vm_backend import Service
from vm_snapshot_export import Export
from vm_snapshot_service import SnapshotService
from vm_snapshots import configured_disks


def image():
    header = bytearray(512)
    header[:4] = b'QFI\xfb'
    header[7] = 3
    header[24:32] = (512).to_bytes(8, 'big')
    return bytes(header)


def tool(exe, args, cancelled=None):
    if args[0] == 'convert':
        Path(args[-1]).write_bytes(image() if 'raw' in args else Path(args[-2]).read_bytes())
    elif args[0] == 'info':
        return '{"format":"qcow2","virtual-size":512}'
    elif args[0] == 'compare':
        if 'raw' not in args:
            assert Path(args[-2]).read_bytes() == Path(args[-1]).read_bytes()
    elif args[0] != 'check':
        raise AssertionError(args)
    return '{}'


class Lease:
    def __init__(self, path):
        self.path = Path(path)
        s = self.path.stat()
        self.file_id, self.size = (s.st_dev, s.st_ino), s.st_size

    def copy_to(self, target, progress, cancelled):
        shutil.copyfile(self.path, target)


class RestoreTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.base = Path(temp.name).resolve()
        self.source = self.base/'copy.zip'
        self.target = self.base/'new,vm'
        self.args = dict(path=str(self.source), target=str(self.target), name='copy')
        self.addCleanup(setattr, vm, 'ROOT', vm.ROOT)
        self.backend = Service(self.base)
        self.addCleanup(self.backend.pool.shutdown)
        vm.ROOT.mkdir()
        for key, value in [('vm_zip_restore.vm_lock', lambda *a:nullcontext()),
                           ('vm_zip_restore.image_command', tool), ('vm_zip_restore.image_tool', lambda f:'mock')]:
            mock = patch(key, value)
            mock.start()
            self.addCleanup(mock.stop)

    def write(self, sha=None, extra=None, fmt='qcow2', payload=None):
        data = payload or image()
        row = dict(file='disk-0.'+fmt, format=fmt, bytes=len(data), virtual_size=512, sha256=sha)
        with zipfile.ZipFile(self.source, 'w') as bundle:
            bundle.writestr('manifest.json', json.dumps(dict(schema=1, kind='independent-disk-backup',
                                                            ram_included=False, disks=[row])))
            bundle.writestr(row['file'], data)
            if extra:
                bundle.writestr(extra, b'bad')

    def plan(self):
        return restore.preview('copy', self.args)[0]

    def run_plan(self, plan, cancelled=lambda:False, progress=lambda *a:None):
        return restore.execute(plan, progress, cancelled, lambda:None)

    def empty(self):
        self.assertFalse(self.target.exists())
        self.assertFalse(vm.config_path('copy').exists())
        self.assertFalse(list(self.base.glob('.qemum-*')))

    def test_roundtrip_export_preview_job_two_disks(self):
        paths = [self.base/('source%d.qcow2'%i) for i in range(2)]
        for i, path in enumerate(paths):
            path.write_bytes(image()+bytes([i]))
        data = dict(cores=4, ram_mb=3072, disk_path=str(paths[0]), iso_path='',
                    network_adapters=[dict(mac='52:54:00:11:22:33', id='old')],
                    extra_args=['-drive','file='+str(paths[1])+',format=qcow2','-display','none'])
        vm.config_path('original').write_text(json.dumps(data))
        svc = SnapshotService(vm.ROOT,'original',None,lambda:data,'mock',run=tool,free=lambda p:10**9)
        export = Export(svc)
        with patch.object(svc,'assert_offline'), patch('vm_snapshot_export.operation_lock',return_value=nullcontext()), \
                patch('vm_snapshot_export.lease_images',lambda files:nullcontext([Lease(p) for p in files])):
            export.execute(export.plan(None,dict(path=str(self.source),export_scope='current',include_config=True,verify=True)))
        before = self.source.read_bytes()
        result = self.backend.zip_restore_preview(self.args)
        self.empty()
        self.assertEqual(len(result['disks']),2)
        args = dict(name='copy',operation_id=result['operation_id'])
        self.backend.snapshot_job_start(args)
        for _ in range(500):
            status = self.backend.snapshot_job_status(args)
            if status['done']:
                break
            time.sleep(.01)
        self.assertTrue(status['done'])
        self.assertNotIn('error',status)
        new = vm.load('copy')
        self.assertEqual(new['cores'],4)
        self.assertNotEqual(new['qmp_port'], vm.qmp_port('original',data))
        self.assertNotEqual(new['network_adapters'][0]['mac'],data['network_adapters'][0]['mac'])
        self.assertNotIn('-display',new['extra_args'])
        self.assertEqual([p.read_bytes() for p in configured_disks(new)], [image()+bytes([i]) for i in range(2)])
        self.assertEqual(before,self.source.read_bytes())
        self.assertEqual(json.loads(vm.config_path('original').read_text()),data)
        self.assertEqual([p.read_bytes() for p in paths],[image()+bytes([i]) for i in range(2)])

    def test_conflicts_no_overwrite(self):
        self.write()
        plan = self.plan()
        self.target.mkdir()
        vm.config_path('copy').write_text('{}')
        result = self.backend.zip_restore_preview(self.args)
        self.assertEqual(len(result['conflicts']),2)
        self.assertFalse(result['operation_id'])
        with self.assertRaises(ValueError):
            self.run_plan(plan)
        self.assertEqual(vm.config_path('copy').read_text(),'{}')
        self.assertFalse(list(self.target.iterdir()))

    def test_disabled_machine_owns_destination(self):
        self.write()
        (vm.ROOT/'old.json.disabled').write_text(json.dumps(dict(disk_path=str(self.target/'disk-0.qcow2'))))
        _, view = restore.preview('copy', self.args)
        self.assertFalse(view['operation_id'])
        self.assertIn('old',view['detail'])
        self.empty()

    def test_space(self):
        self.write()
        with patch.object(restore.shutil,'disk_usage',return_value=shutil._ntuple_diskusage(1,1,0)):
            self.assertFalse(self.backend.zip_restore_preview(self.args)['operation_id'])
            with self.assertRaisesRegex(ValueError,'места'):
                self.run_plan(self.plan())
        self.empty()

    def test_corruption(self):
        self.source.write_bytes(b'broken')
        with self.assertRaises(ValueError):
            self.plan()
        self.write('0'*64)
        with self.assertRaisesRegex(ValueError,'SHA-256'):
            self.run_plan(self.plan())
        self.write()
        self.source.write_bytes(self.source.read_bytes().replace(image(),b'X'+image()[1:]))
        with self.assertRaises(zipfile.BadZipFile):
            self.run_plan(self.plan())
        self.empty()

    def test_entries(self):
        link = zipfile.ZipInfo('README.txt')
        link.external_attr = stat.S_IFLNK << 16
        for item in ('../escape','C:/bad','/file','folder\\file','disk-1.raw',link):
            self.write(extra=item)
            with self.assertRaises(ValueError):
                self.plan()
        self.empty()

    def test_backing_forbidden(self):
        self.write(payload=image()[:8]+b'X'+image()[9:])
        with self.assertRaisesRegex(ValueError,'QCOW2'):
            self.run_plan(self.plan())
        self.empty()

    def test_cancel_retry_legacy_no_sha_or_parameters(self):
        self.write()
        progress=[]
        with self.assertRaises(InterruptedError):
            self.run_plan(self.plan(),lambda:bool(progress),lambda *a:progress.append(a))
        self.empty()
        self.run_plan(self.plan())
        self.assertEqual(vm.load('copy')['ram_mb'],2048)

    def test_changed_after_preview(self):
        self.write()
        plan = self.plan()
        self.write(sha=hashlib.sha256(image()).hexdigest())
        with self.assertRaisesRegex(ValueError,'изменился'):
            self.run_plan(plan)
        self.empty()

    def test_rollback_on_config_failure(self):
        self.write()
        publish = restore.publish
        def fail(source,target):
            if target.suffix == '.json':
                raise OSError('registration')
            publish(source,target)
        with patch.object(restore,'publish',fail), self.assertRaises(OSError):
            self.run_plan(self.plan())
        self.empty()

    def test_raw_conversion(self):
        self.write(fmt='raw',payload=b'x'*512)
        with patch.object(restore,'image_command',wraps=tool) as command:
            self.run_plan(self.plan())
            self.assertEqual([c.args[1][0] for c in command.call_args_list],['convert','compare','info','check'])
        self.assertEqual(vm.load('copy')['disk_format'],'qcow2')

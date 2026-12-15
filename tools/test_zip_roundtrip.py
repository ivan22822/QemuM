"""Windows-only offline acceptance using disposable media, no guest boot."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT/'src/backend'))
import vm
from vm_snapshot_export import Export
from vm_snapshot_service import SnapshotService
from vm_snapshots import image_command, configured_disks
from vm_zip_restore import preview, execute


def stopped(*args):
    raise ConnectionRefusedError('private fixture')


def main():
    exe, io = shutil.which('qemu-img'), shutil.which('qemu-io')
    if os.name != 'nt' or not exe or not io:
        raise RuntimeError('Windows, qemu-img and qemu-io are required.')
    with tempfile.TemporaryDirectory(prefix='qemum-roundtrip-') as folder:
        root = Path(folder).resolve()
        vm.ROOT = root/'machines'
        vm.ROOT.mkdir()
        sources = [root/'first.qcow2', root/'second.qcow2']
        for i, disk in enumerate(sources):
            image_command(exe, ['create','-f','qcow2',str(disk),'16M'])
            image_command(io, ['-f','qcow2','-c','write -P %d 0 4096' % (i+1),str(disk)])
        data = dict(cores=1, ram_mb=512, iso_path='', disk_path=str(sources[0]),
                    extra_args=['-drive','file='+str(sources[1]).replace(',',',,')+',format=qcow2,if=virtio'])
        config = vm.config_path('original')
        config.write_text(json.dumps(data))
        original = [p.read_bytes() for p in sources+[config]]
        service = SnapshotService(vm.ROOT,'original',stopped,lambda:data,exe,processes=lambda:[])
        export = Export(service)
        for fmt in ('qcow2','raw'):
            archive = root/(fmt+'.zip')
            name = 'copy-'+fmt
            export.execute(export.plan(None,dict(path=str(archive),format=fmt,verify=True,
                                                 export_scope='current',include_config=True)))
            before = hashlib.sha256(archive.read_bytes()).digest()
            plan, view = preview(name, dict(path=str(archive),target=str(root/name)))
            assert not view['conflicts'], view
            execute(plan, print, lambda:False, lambda:None)
            disks = configured_disks(vm.load(name))
            assert len(disks) == 2
            for src, dst in zip(sources, disks):
                assert dst.parent == root/name
                image_command(exe,['compare','-f','qcow2','-F','qcow2',str(src),str(dst)])
            assert before == hashlib.sha256(archive.read_bytes()).digest()
            assert original == [p.read_bytes() for p in sources+[config]]
            print(fmt, 'two-disk offline roundtrip OK')


if __name__ == '__main__':
    main()

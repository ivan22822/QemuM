"""Test both RPC plans on the exact imported disks. Never invoke delete."""
import json
from pathlib import Path
from unittest.mock import patch

from vm_backend import Service
from vm_snapshot_service import SnapshotService
from vm_snapshots import configured_disks
import vm


def offline(*args):
    raise ConnectionRefusedError('isolated test machine')


def check_pair(base, name, exe, evidence=None):
    service = Service(base)
    paths = [base/name/('disk-%d.qcow2'%i) for i in range(2)]
    try:
        assert list(configured_disks(vm.load(name))) == paths
        # The private guest is stopped. Do not query host VMs or process lists.
        snapshots = SnapshotService(vm.ROOT,name,offline,lambda:vm.load(name),exe,processes=lambda:[])
        with patch.object(service,'query',offline), patch('vm_storage.qemu_processes',return_value=[]), \
                patch('vm_snapshot_service.manager_service',return_value=snapshots):
            keep = service.delete_plan(dict(name=name,remove_files=False))
            remove = service.delete_plan(dict(name=name,remove_files=True))
            assert {Path(row[0]) for row in keep['kept']} >= set(paths), keep
            assert set(paths) <= set(map(Path,remove['files'])), remove
            assert not remove['missing']
            export = service.snapshot_export_plan(dict(name=name,options=dict(
                path=str(base/('again-'+name+'.zip')),export_scope='current',format='qcow2',verify=True)))
            assert [Path(row['path']) for row in export['disks']] == paths, export
            assert all(p.is_file() for p in paths)
            if evidence:
                evidence.mkdir(parents=True,exist_ok=True)
                for mode,plan in [('keep',keep),('remove',remove)]:
                    (evidence/(name+'-'+mode+'.json')).write_text(json.dumps(plan),encoding='utf-8')
        print(name,'configured_disks, delete_plan x2, snapshot_export_plan OK')
    finally:
        service.pool.shutdown()

"""Opt-in acceptance on a registered, powered-off disposable VirtualBox fixture."""
import argparse
import hashlib
from pathlib import Path
import subprocess
import tempfile

from test_vbox_move import vm, preview, execute
from vm_vbox import vbox_exe


def digest(path):
    h = hashlib.sha256()
    with path.open('rb') as f:
        for chunk in iter(lambda: f.read(4*1024**2), b''):
            h.update(chunk)
    return h.digest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('fixture',type=Path,help='Registered test .vbox with an active child and a known file')
    parser.add_argument('--boot',action='store_true',help='Open the disposable copy in QEMU TCG without networking')
    parser.add_argument('--bios',help='Trusted combined OVMF .fd for an EFI fixture')
    parser.add_argument('--work',type=Path,help='Existing scratch directory with room for RAW and QCOW2')
    args = parser.parse_args()
    if not vbox_exe():
        parser.error('VBoxManage is required. No test performed.')
    if args.fixture.suffix.lower() != '.vbox':
        parser.error('Expected .vbox')
    subprocess.run([vbox_exe(),'--version'],check=True)
    subprocess.run([vm.qemu_executable(),'--version'],check=True)
    with tempfile.TemporaryDirectory(dir=args.work,prefix='qemum-chain-') as tmp:
        base = Path(tmp).resolve()
        vm.ROOT = base/'machines'
        vm.ROOT.mkdir()
        plan,view = preview('chaincopy',dict(path=str(args.fixture.absolute()),target=str(base/'copy'),
                                           offline=True,driver=True,network='off',bios=args.bios))
        if view['conflicts'] or not plan['known'] or not any(len(d['chain'])>1 for d in plan['info']['disks']):
            parser.error('Expected powered-off snapshot chain. '+' '.join(view['conflicts']))
        for disk in plan['info']['disks']:
            print(disk['model'],disk['port'],disk['unit'],'layers',len(disk['chain']))
        before = {p:digest(p) for p in plan['files']}
        try:
            execute(plan,print,lambda:False,lambda:None)
            print('QCOW2 compared with clone of active state.')
            if args.boot:
                print('Check the known files in the guest, then shut it down. No automatic guest verdict.')
                command = vm.build_args('chaincopy',vm.load('chaincopy'),accelerator='tcg')
                subprocess.run([vm.qemu_executable(),*command,'-snapshot'],check=True)
        finally:
            if any(digest(p)!=value for p,value in before.items()):
                raise RuntimeError('Source contents changed during the test.')
            print('Source SHA-256 unchanged.')


if __name__ == '__main__':
    main()

"""Windows-only disposable standalone VDI smoke test, no actual OS boot."""
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'src/backend'))
import vm
from vm_snapshots import image_command
from vm_vbox_move import preview, execute


def main():
    image, io = shutil.which('qemu-img'), shutil.which('qemu-io')
    if os.name != 'nt' or not image or not io:
        raise RuntimeError('Requires Windows, qemu-img and qemu-io.')
    with tempfile.TemporaryDirectory(prefix='qemum-move-') as tmp:
        base = Path(tmp).resolve()
        vm.ROOT = base/'machines'
        vm.ROOT.mkdir()
        source = base/'sample.vdi'
        image_command(image,['create','-f','vdi',str(source),'16M'])
        image_command(io,['-f','vdi','-c','write -P 0x5a 0 4096',str(source)])
        before = hashlib.sha256(source.read_bytes()).digest()
        for bus in ('sata','ide'):
            name = 'copy-'+bus
            plan, view = preview(name,dict(path=str(source),target=str(base/name),network='off',
                                           offline=True,driver=True,standalone='bios-'+bus))
            assert not view['conflicts'], view
            execute(plan,print,lambda:False,lambda:None)
            data = vm.load(name)
            image_command(image,['compare','-f','vdi','-F','qcow2',str(source),data['disk_path']])
            args = vm.build_args(name,data,accelerator='tcg')
            args[args.index('-display')+1] = 'none'
            with subprocess.Popen([vm.qemu_executable(),'-S','-monitor','stdio']+args,
                                  stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE) as guest:
                try:
                    out, err = guest.communicate(b'info block\nquit\n',timeout=30)
                except subprocess.TimeoutExpired:
                    guest.kill()
                    guest.communicate()
                    raise
                assert guest.returncode == 0 and b'vboxdisk0' in out, err
            assert hashlib.sha256(source.read_bytes()).digest() == before
            print(bus, 'VDI compare and paused QEMU device check OK')


if __name__ == '__main__':
    main()

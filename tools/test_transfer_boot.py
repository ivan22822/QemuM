"""Disposable BIOS guest reads CONTROL.TXT via INT 13h from every disk."""
import hashlib
import json
from pathlib import Path
import secrets
import struct
import subprocess
import tempfile

from test_zip_roundtrip import ROOT, vm, Export, SnapshotService, stopped, image_command
import vm_zip_restore as restore
from transfer_lifecycle import check_pair
from vm_snapshots import image_tool


def medium(path, count):
    b = bytearray(16*1024**2)
    sector = (ROOT/'tests/marker.bin').read_bytes()
    assert len(sector) == 512 and sector[-2:] == b'\x55\xaa'
    b[:512] = sector
    b[509] = count
    for start in (512, 33*512):
        b[start:start+6] = b'\xf8\xff\xff\xff\xff\xff'
    struct.pack_into('<11sB14xHI', b, 65*512, b'CONTROL TXT', 32, 2, 32)
    value = secrets.token_hex(16).encode()
    b[97*512:97*512+32] = value
    path.write_bytes(b)
    return value


def boot(name, expected):
    args = vm.build_args(name, vm.load(name), accelerator='tcg')
    args[args.index('-display')+1] = 'none'
    result = subprocess.run([vm.qemu_executable(), *args, '-snapshot', '-no-reboot',
                             '-debugcon', 'stdio', '-device', 'isa-debug-exit,iobase=0xf4,iosize=4'],
                            capture_output=True, timeout=45)
    if result.returncode != 33 or result.stdout != expected:
        raise RuntimeError((name, result.returncode, result.stdout, result.stderr))
    print(name, 'BIOS TCG CONTROL.TXT OK', len(expected)//32, flush=True)


def digest(paths):
    return [hashlib.sha256(p.read_bytes()).digest() for p in paths]


def cancel_and_retry(module, plan, name, root):
    seen = []
    def progress(*args):
        seen.append(args)
    try:
        module.execute(plan,progress,lambda:bool(seen),lambda:None)
    except InterruptedError:
        assert seen and not (root/name).exists() and not vm.config_path(name).exists()
        assert not list(root.glob('.qemum-*'))
    else:
        raise AssertionError('Cancellation ignored')
    module.execute(plan,lambda *a:None,lambda:False,lambda:None)


def main():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        vm.ROOT = root/'machines'
        vm.ROOT.mkdir()
        exe = image_tool(vm.qemu_executable)
        raw = root/'start.raw'
        expected = b''
        disks = []
        for n in range(2):
            expected += medium(raw, 2)
            disks.append(root/('%d.qcow2'%n))
            image_command(exe, ['convert','-f','raw','-O','qcow2',str(raw),str(disks[-1])])
        data = dict(cores=1,ram_mb=256,iso_path='',disk_path=str(disks[0]),
                    extra_args=['-drive','file='+str(disks[1]).replace(',',',,')+',format=qcow2,if=virtio'])
        config = vm.config_path('original')
        config.write_text(json.dumps(data))
        original = digest(disks+[config])
        export = Export(SnapshotService(vm.ROOT,'original',stopped,lambda:data,exe,processes=lambda:[]))
        for fmt in ('qcow2','raw'):
            archive = root/(fmt+'.zip')
            export.execute(export.plan(None,dict(path=str(archive),format=fmt,verify=True,
                                                 export_scope='current',include_config=True)))
            before = digest([archive])
            plan, view = restore.preview(fmt,dict(path=str(archive),target=str(root/fmt)))
            assert not view['conflicts'], view
            cancel_and_retry(restore,plan,fmt,root)
            check_pair(root,fmt,exe,ROOT/'build/transfer-plans')
            boot(fmt, expected)
            assert digest([archive]) == before and digest(disks+[config]) == original


if __name__ == '__main__':
    main()

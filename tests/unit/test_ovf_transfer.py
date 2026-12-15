"""Synthetic OVF descriptors. No installed VirtualBox required."""
import hashlib
import io
from pathlib import Path
import sys
import tarfile
import tempfile
import unittest
import uuid

sys.path.insert(0,str(Path(__file__).resolve().parents[2]/'src/backend'))
import vm_ovf as ovf



def package(root, disks):
    refs, devices, entries = [], [], []
    for port, disk in enumerate(disks):
        ident = uuid.uuid4()
        refs.append(f'<File ovf:id="f{port}" ovf:href="{disk.name}"/>')
        entries.append(f'<Disk ovf:fileRef="f{port}" ovf:capacity="16777216" vbox:uuid="{ident}" '
                       'ovf:format="http://www.vmware.com/interfaces/specifications/vmdk.html#streamOptimized"/>')
        devices.append(f'<AttachedDevice type="HardDisk" port="{port}"><Image uuid="{ident}"/></AttachedDevice>')
    xml = f"""<Envelope xmlns="{ovf.OVF[1:-1]}" xmlns:ovf="{ovf.OVF[1:-1]}" xmlns:vbox="{ovf.VBOX[1:-1]}">
    <References>{''.join(refs)}</References><DiskSection>{''.join(entries)}</DiskSection>
    <VirtualSystem><vbox:Machine uuid="{uuid.uuid4()}" OSType="Linux">
    <Hardware><CPU count="1"/><Memory RAMSize="256"/></Hardware>
    <StorageControllers><StorageController name="SATA" type="AHCI">{''.join(reversed(devices))}
    </StorageController></StorageControllers></vbox:Machine></VirtualSystem></Envelope>"""
    desc, mf, ova = [root/('demo.'+ext) for ext in ('ovf','mf','ova')]
    desc.write_bytes(xml.encode())
    mf.write_text(''.join(f'SHA256 ({p.name}) = {hashlib.sha256(p.read_bytes()).hexdigest()}\n'
                          for p in [desc,*disks]))
    with tarfile.open(ova,'w',format=tarfile.USTAR_FORMAT) as tar:
        for path in [desc,mf,*disks]:
            tar.add(path,arcname=path.name)
    return desc, ova


class ExportTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()
        self.disks = [self.root/('file%d.vmdk'%n) for n in range(2)]
        for disk in self.disks:
            disk.write_bytes(b'placeholder')
        self.desc,self.ova = package(self.root,self.disks)

    def test_order_and_preview(self):
        for source in (self.desc,self.ova):
            info = ovf.parse(source)
            self.assertEqual([d['chain'][0]['member'] for d in info['disks']],['file0.vmdk','file1.vmdk'])
            self.assertEqual(info['manifest'],'demo.mf')

    def test_bad_manifest(self):
        self.desc.write_bytes(self.desc.read_bytes()+b' ')
        with self.assertRaisesRegex(ValueError,'хеш OVF'):
            ovf.parse(self.desc)

    def test_bad_disk(self):
        self.disks[0].write_bytes(b'damaged')
        layer = ovf.parse(self.desc)['disks'][0]['chain'][0]
        with self.assertRaisesRegex(ValueError,'хеш'):
            ovf.stage(layer,self.root/'stage',lambda *a:None,lambda:None)

    def test_unsafe_tar(self):
        for name,kind in [('../out.ovf',tarfile.REGTYPE),('file.ovf',tarfile.SYMTYPE),
                          ('file.ovf',tarfile.LNKTYPE),('C:bad.ovf',tarfile.REGTYPE)]:
            with tarfile.open(self.ova,'w') as t:
                item = tarfile.TarInfo(name)
                item.size = 1
                item.type = kind
                t.addfile(item,io.BytesIO(b'x'))
            with self.assertRaises(ValueError):
                ovf.index(self.ova)

    def test_unsupported_controller_or_path(self):
        self.desc.with_suffix('.mf').unlink()
        xml = self.desc.read_bytes()
        for old,new in [(b'AHCI',b'SCSI'),(b'file0.vmdk',b'../file0.vmdk'),(b'port="1"',b'port="0"')]:
            self.desc.write_bytes(xml.replace(old,new))
            with self.assertRaises(ValueError):
                ovf.parse(self.desc)

    def test_cancel_stream(self):
        layer = ovf.parse(self.ova)['disks'][0]['chain'][0]
        def stop():
            raise InterruptedError()
        with self.assertRaises(InterruptedError):
            ovf.stage(layer,self.root/'stage',lambda *a:None,stop)

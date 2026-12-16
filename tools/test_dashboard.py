"""Portable model test. Windows also uses the exact build source manifest."""
from pathlib import Path
import tempfile
import subprocess
import sys
import shutil
import build

if __name__=='__main__':
    with tempfile.TemporaryDirectory() as tmp:
        exe=Path(tmp)/'DashboardTests.exe'
        test=build.ROOT/'tests/gui/DashboardTests.cs'
        if sys.platform=='darwin':
            api=Path('/Library/Frameworks/Mono.framework/Versions/Current/lib/mono/4.8-api')
            refs=['-r:'+str(api/(n+'.dll')) for n in ('mscorlib','System','System.Core','System.Windows.Forms',
                  'System.Drawing','System.Web.Extensions','System.Xml','System.Net.Http','System.Configuration',
                  'System.IO.Compression','System.IO.Compression.FileSystem')]
            flags=['csc','-nologo','-langversion:5','-target:exe','-nostdlib','-noconfig',*refs]
            subprocess.run(flags+['-out:'+str(exe),'-main:DashboardTests',*map(str,build.SOURCES),str(test)],check=True)
            subprocess.run(['mono',str(exe)],check=True)
            subprocess.run(flags+['-out:'+str(Path(tmp)/'Switch.exe'),'-main:SwitchService',
                           *map(str,sorted((build.ROOT/'src/switch').glob('*.cs')))],check=True)
            print('Switch compile PASS')
        else:
            build.compile_program(exe,'DashboardTests',[test],manifest=build.GUI/'app.manifest')
            shutil.copyfile(build.GUI/'VMManager.exe.config',str(exe)+'.config')
            subprocess.run([exe],check=True)
            print('Dashboard model PASS')
            if '--ui' in sys.argv:
                root=Path(tempfile.mkdtemp(prefix='qemum-ui-'))
                print(root,flush=True)
                subprocess.run([exe,root],check=True,timeout=120)
                print('Dashboard and stand diagram UI fixture PASS, inspect PNGs')
        if '--cable' in sys.argv:
            cable=Path(tmp)/'DashboardCableTests.exe'
            compiler=['csc'] if sys.platform=='darwin' else [build.compiler()]
            subprocess.run(compiler+['/nologo','/main:DashboardCableTests','/reference:System.Web.Extensions.dll',
                '/out:'+str(cable),*map(str,sorted((build.ROOT/'src/switch').glob('*.cs'))),
                str(build.ROOT/'tests/switch/DashboardCableTests.cs')],check=True)
            subprocess.run((['mono'] if sys.platform=='darwin' else [])+[str(cable)],check=True,timeout=20)

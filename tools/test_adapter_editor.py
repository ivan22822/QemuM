from pathlib import Path
import subprocess
import shutil
import os
from build import compile_program, GUI

if __name__ == '__main__':
    os.chdir(Path(__file__).resolve().parents[1])
    out = Path('build/editor').resolve()
    out.mkdir(exist_ok=True, parents=True)
    exe = out / 'AdapterEditorTests.exe'
    compile_program(exe, 'AdapterEditorTests', [Path('tests/gui/AdapterEditorTests.cs')],
                    manifest=GUI / 'app.manifest')
    shutil.copyfile(GUI / 'VMManager.exe.config', str(exe) + '.config')
    subprocess.run([exe, out], timeout=30, check=True)
    print('PASS', out)

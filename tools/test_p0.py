"""WinForms gallery. Percentages are Control.Scale factors relative to host DPI."""
import concurrent.futures
import shutil
import subprocess
import sys
from build import ROOT, GUI, compile_program

exe = ROOT / 'build/P0Gallery.exe'


def render(pair):
    theme, percent = pair
    folder = ROOT / 'build/p0-gallery' / f'{theme}-{percent}'
    folder.mkdir(parents=True, exist_ok=True)
    code = subprocess.call([exe, folder, theme, 'all', str(percent / 100)], timeout=900)
    print(folder.name, code, flush=True)
    return code


def checks():
    out = ROOT / 'build/p0-tests'
    out.mkdir(parents=True, exist_ok=True)
    for name, args in [('ThemeTests', [out / 'theme.log']),
                       ('StandNicDialogTests', [out]),
                       ('HotNetworkDialogTests', [out / 'hot.png']),
                       ('HotNetworkDialogTests', [out / 'running.png', 'active'])]:
        program = out / (name + '.exe')
        compile_program(program, name, [ROOT / ('tests/gui/' + name + '.cs')],
                        manifest=GUI / 'app.manifest')
        shutil.copy2(GUI / 'VMManager.exe.config', str(program) + '.config')
        subprocess.run([program, *args], timeout=180, check=True)
        print(name, 'PASS', flush=True)


if __name__ == '__main__':
    if sys.argv[1:] == ['--checks']:
        checks()
        sys.exit(0)
    compile_program(exe, 'ThemeGallery', [ROOT / 'tests/gui/ThemeGallery.cs'],
                    manifest=GUI / 'app.manifest')
    shutil.copy2(GUI / 'VMManager.exe.config', str(exe) + '.config')
    with concurrent.futures.ThreadPoolExecutor(2) as pool:
        results = list(pool.map(render, [(theme, int(p)) for p in
                            (sys.argv[1:] or [100, 125, 150, 200]) for theme in ['Light', 'Dark']]))
    sys.exit(int(any(results)))

"""Build alpha artifacts from a fresh source-only directory; never publish or install."""
import hashlib
import json
from pathlib import Path
import re
from release_version import VERSION_PATTERN
import shutil
import subprocess
import tempfile
import zipfile

from build import ROOT, GUI, compiler, compile_program, copy_runtime, build_icon

VERSION = (ROOT / 'VERSION').read_text(encoding='utf-8').strip()
OUT = ROOT / 'build' / 'release' / VERSION
BUILD_NUMBER = int((ROOT / 'BUILD-NUMBER').read_text(encoding='ascii').strip()) if (ROOT / 'BUILD-NUMBER').exists() else 0
if BUILD_NUMBER:
    OUT = OUT / f'build.{BUILD_NUMBER}'
LAUNCHER = ROOT / 'src' / 'launcher'


def hash_file(path):
    with Path(path).open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def compile_launcher(output, main, sources, resources=()):
    args = [compiler(), '/nologo', '/platform:x64', '/optimize+', '/target:winexe',
            '/main:' + main, '/out:' + str(output),
            '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll',
            '/reference:System.Web.Extensions.dll', '/reference:System.IO.Compression.dll',
            '/reference:System.IO.Compression.FileSystem.dll',
            '/win32manifest:' + str(GUI / 'app.manifest')]
    if any(Path(source).name == 'Launcher.cs' for source in sources):
        args.extend(('/define:QEMUM_UPDATER', str(GUI / 'ThemePalette.cs')))
    icon = ROOT / 'build' / 'tools' / 'app.ico'
    if icon.is_file():
        args.append('/win32icon:' + str(icon))
    args.extend('/resource:' + str(ROOT / 'assets' / 'fonts' / ('Unbounded-'+str(weight)+'.ttf')) + ',QemuM.Unbounded.'+str(weight) for weight in (400,500,600,700,800,900))
    args.append('/resource:'+str(ROOT/'assets/fonts/Unbounded-OFL.txt')+',QemuM.Unbounded.License')
    args.extend('/resource:' + str(path) + ',' + name for path, name in resources)
    subprocess.run(args + [str(LAUNCHER / 'UpdateCore.cs'), str(LAUNCHER / 'BootstrapUI.cs'), str(GUI / 'UiTypography.cs')] + [str(path) for path in sources], check=True)


def release(patch=False):
    if not VERSION_PATTERN.fullmatch(VERSION):
        raise ValueError('Unsupported version')
    icon = build_icon()
    OUT.mkdir(parents=True, exist_ok=True)
    launcher = OUT / 'QemuM.exe'
    compile_launcher(launcher, 'Launcher', [LAUNCHER / 'Launcher.cs'])
    package = OUT / ('QemuM-' + VERSION + '-app.zip')
    with tempfile.TemporaryDirectory(prefix='release-source-', dir=ROOT / 'build') as temporary:
        stage = Path(temporary)
        copy_runtime(stage)
        shutil.copy2(launcher, stage / 'QemuM.Update.exe')
        compile_program(stage / 'VMManager.exe', icon=icon,
                        manifest=GUI / 'app.manifest')
        shutil.copy2(GUI / 'VMManager.exe.config', stage / 'VMManager.exe.config')
        shutil.copy2(ROOT / 'docs' / 'ALPHA-GUIDE.md', stage / 'ALPHA-GUIDE.md')
        shutil.copy2(ROOT / 'docs' / 'UPDATE-PROTOCOL.md', stage / 'UPDATE-PROTOCOL.md')
        shutil.copy2(ROOT / 'docs' / 'SNAPSHOTS.md', stage / 'SNAPSHOTS.md')
        shutil.copy2(ROOT / 'docs' / 'STANDS.md', stage / 'STANDS.md')
        shutil.copy2(ROOT / 'docs' / 'CORE-ULTRA-WHPX.md', stage / 'CORE-ULTRA-WHPX.md')
        files = {path.relative_to(stage).as_posix(): hash_file(path)
                 for path in sorted(stage.rglob('*')) if path.is_file()}
        manifest = dict(schema=1, min_launcher_protocol=1, version=VERSION, build=BUILD_NUMBER, channel='alpha',
                        entrypoint='VMManager.exe', requires_python=True, files=files)
        (stage / 'package.json').write_text(json.dumps(manifest, indent=2), encoding='utf-8')
        with zipfile.ZipFile(package, 'w', zipfile.ZIP_DEFLATED) as archive:
            for path in sorted(stage.rglob('*')):
                if path.is_file():
                    archive.write(path, path.relative_to(stage).as_posix())
    digest = hash_file(package)
    digest_path = OUT / 'app.sha256'
    digest_path.write_text(digest + '\n', encoding='ascii')
    asset_name=f'QemuM-{VERSION}-build.{BUILD_NUMBER}-app.zip' if BUILD_NUMBER else package.name
    update = dict(schema=1, min_launcher_protocol=1, version=VERSION, build=BUILD_NUMBER, channel='alpha',
                  url=f'https://github.com/ivan22822/QemuM/releases/download/v{VERSION}/{asset_name}',
                  sha256=digest)
    (OUT / 'update.json').write_text(json.dumps(update, indent=2), encoding='utf-8')
    refresh = OUT / 'QemuM-Refresh.exe'
    compile_launcher(refresh, 'Launcher', [LAUNCHER / 'Launcher.cs'],
                     [(OUT / 'update.json', 'QemuM.SetupRecoveryFeed')])
    setup = OUT / ('QemuM-' + VERSION + '-Setup.exe')
    if not patch:
        compile_launcher(setup, 'Setup', [LAUNCHER / 'Setup.cs'],
                         [(package, 'app.zip'), (digest_path, 'app.sha256'), (launcher, 'QemuM.exe'),
                          (refresh, 'QemuM-Refresh.exe')])
    assets = ([setup] if not patch else []) + [package, launcher, refresh, OUT / 'update.json']
    (OUT / 'SHA256SUMS.txt').write_text(
        ''.join(hash_file(path) + '  ' + path.name + '\n' for path in assets), encoding='ascii')
    print('Release artifacts:', OUT)


if __name__ == '__main__':
    import argparse
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--patch',action='store_true',help='Build application patch and updater without installer')
    release(parser.parse_args().patch)

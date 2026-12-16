"""Build an isolated development copy. Never deploy to an installed manager."""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import json
import hashlib

ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / 'build' / 'app'
GUI = ROOT / 'src' / 'gui'
SOURCES = [GUI / name for name in ('VMManager.cs', 'Dashboard.cs', 'BackendRequests.cs', 'GraphicsResources.cs', 'AnimationClock.cs', 'DialogMotion.cs', 'GuiLaunchSettings.cs', 'PolarTheme.cs', 'ThemePalette.cs', 'ThemeRuntime.cs', 'AppearanceDialog.cs',
    'WorkspaceView.cs', 'VirtualLibrary.cs', 'MotionControls.cs', 'UiTypography.cs', 'ReferenceIcons.cs', 'EditorControls.cs', 'DistroAppearance.cs', 'SupportWindow.cs', 'SnapshotsUi.cs', 'VirtualBoxMove.cs', 'StandsUi.cs', 'StandNetworkEditor.cs', 'StandIpv4Dialog.cs', 'StandDiagramLayout.cs', 'DisksAndDriversDialog.cs', 'AssemblyInfo.cs')]
REFERENCES = ['/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll',
              '/reference:System.Web.Extensions.dll']
HIDDEN = getattr(subprocess, 'CREATE_NO_WINDOW', 0)


def compiler():
    windows = Path(os.environ.get('WINDIR', r'C:\Windows'))
    for framework in ('Framework64', 'Framework'):
        path = windows / 'Microsoft.NET' / framework / 'v4.0.30319' / 'csc.exe'
        if path.is_file():
            return str(path)
    raise RuntimeError('Windows .NET Framework compiler csc.exe was not found.')


def compile_program(output, main=None, extra=(), icon=None, manifest=None):
    output = Path(output)
    output.parent.mkdir(parents=True, exist_ok=True)
    args = [compiler(), '/nologo', '/platform:x64', '/optimize+', '/target:winexe',
            '/out:' + str(output), *REFERENCES]
    for weight in (400, 500, 600, 700, 800, 900):
        font = ROOT / 'assets' / 'fonts' / f'Unbounded-{weight}.ttf'
        args.append(f'/resource:{font},QemuM.Unbounded.{weight}')
    if main:
        args.append('/main:' + main)
    if icon:
        args.append('/win32icon:' + str(icon))
    if manifest:
        args.append('/win32manifest:' + str(manifest))
    subprocess.run(args + [str(path) for path in (*SOURCES, *extra)], check=True)


def copy_runtime(target):
    target = Path(target)
    target.mkdir(parents=True, exist_ok=True)
    for path in (ROOT / 'src' / 'backend').iterdir():
        if path.is_file() and path.suffix in ('.py', '.cmd'):
            shutil.copy2(path, target / path.name)
    shutil.copytree(ROOT / 'assets' / 'visual-assets', target / 'visual-assets', dirs_exist_ok=True)
    shutil.copy2(ROOT / 'assets' / 'fonts' / 'Unbounded-OFL.txt', target / 'Unbounded-OFL.txt')
    compile_switch(target)


def compile_switch(target):
    target=Path(target);target.mkdir(parents=True,exist_ok=True);output=target/'QemuM.Switch.exe'
    sources=sorted((ROOT/'src/switch').glob('*.cs'))
    subprocess.run([compiler(),'/nologo','/platform:x64','/target:exe','/optimize+','/main:SwitchService','/reference:System.Web.Extensions.dll','/out:'+str(output)]+list(map(str,sources)),check=True)
    (target/'switch-manifest.json').write_text(json.dumps(dict(protocol=1,sha256=hashlib.sha256(output.read_bytes()).hexdigest(),sources={p.name:hashlib.sha256(p.read_bytes()).hexdigest() for p in sources}),indent=2),encoding='utf-8')


def build_icon():
    work = ROOT / 'build' / 'tools'
    work.mkdir(parents=True, exist_ok=True)
    helper = work / 'IconBuilder.exe'
    compile_program(helper, 'IconBuilder', (GUI / 'IconBuilder.cs',))
    icon = work / 'app.ico'
    subprocess.run([str(helper), str(icon)], check=True, creationflags=HIDDEN)
    return icon


def build():
    icon = build_icon()
    copy_runtime(APP)
    compile_program(APP / 'VMManager.exe', icon=icon, manifest=GUI / 'app.manifest')
    shutil.copy2(GUI / 'VMManager.exe.config', APP / 'VMManager.exe.config')
    print('Development build:', APP / 'VMManager.exe')


if __name__ == '__main__':
    argparse.ArgumentParser(description=__doc__).parse_args()
    build()

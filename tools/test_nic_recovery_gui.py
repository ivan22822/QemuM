"""Exercise the stand inspector with a disposable backend or the live Alpine fixture."""
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from build import ROOT, GUI, HIDDEN, compile_program


def build_recovery(root):
    helper = root / 'helper'
    helper.mkdir(exist_ok=True)
    for script in (ROOT / 'src/backend').glob('*.py'):
        shutil.copy2(script, helper / script.name)
    compile_program(helper / 'Recovery.exe', 'NicRecoveryTests',
                    [ROOT / 'tests/gui/NicRecoveryTests.cs'], manifest=GUI / 'app.manifest')


def check_recovery(root, key, vm, mode='live'):
    helper = root / 'helper'
    result = subprocess.run([helper / 'Recovery.exe', root, sys.executable, key, vm, mode],
                            env=dict(os.environ, QEMUM_APP_DIR=str(helper), QEMUM_DATA_DIR=str(root)),
                            timeout=85, creationflags=HIDDEN)
    error = root / 'gui-error.txt'
    if error.exists():
        raise RuntimeError(error.read_text(encoding='utf-8-sig'))
    result.check_returncode()


if __name__ == '__main__':
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        build_recovery(root)
        shutil.copyfile(ROOT / 'tests/gui/nic_recovery_fixture.py', root / 'helper/vm_backend.py')
        for mode in ('refuse', 'accept'):
            (root / 'mode').write_text(mode)
            check_recovery(root, 'test', 'Alpine', mode)
            assert (root / 'calls').read_text() == 'xxr'
            (root / 'calls').unlink()
            print(mode, 'PASS')
        (root / 'mode').write_text('route:b')
        observations = []
        for _ in range(2):
            check_recovery(root, 'test', 'Alpine', 'route:b')
            observations.append((root / 'observed.json').read_text(encoding='utf-8-sig'))
            (root / 'observed.json').unlink()
        calls = (root / 'rpc').read_text().splitlines()
        assert observations[0] == observations[1] and calls.count('stand_overview') >= 2
        assert 'stand_hot_network' not in calls and 'stand_execute' not in calls, calls
        print('route restart PASS')

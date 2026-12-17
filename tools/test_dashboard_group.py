"""Opt-in Windows test: five disposable QEMUs and two real WinForms sessions."""
from contextlib import ExitStack
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import uuid
from build import ROOT
from test_nic_recovery_gui import build_recovery,check_recovery
sys.path.insert(0,str(ROOT/'src/backend'))
from vm_backend import Service
from vm_stands import Store,create
from vm_stand_plan import upgrade
from vm_stand_runtime import reserve


def exercise(root,windows=False):
    if windows:
        os.environ['SDL_VIDEO_WINDOW_POS']='-4000,-4000'
        os.environ['SDL_VIDEO_WINDOW_POSITION']='-4000,-4000'

    build_recovery(root)
    names=['dash-'+uuid.uuid4().hex[:8] for _ in range(5)]
    (root/'machines').mkdir()
    with ExitStack() as locks:
        for name in names:
            disk=root/(name+'.qcow2')
            subprocess.run(['qemu-img','create','-q','-f','qcow2',str(disk),'2M'],check=True)
            data=dict(label='Twin',disk_path=str(disk),iso_path='',disk_format='qcow2',ram_mb=128,cores=1,
                      launch_profile='tcg',qmp_port=locks.enter_context(reserve()).getsockname()[1],
                      vga='none',extra_args=['-display','none','-monitor','none'],
                      network_adapters=[dict(id='lan',type='user',restrict=True,model='e1000e')])
            if windows and name in names[2:]:
                data.update(vga='std',screen_width=640,screen_height=480,extra_args=['-monitor','none'])
            (root/'machines'/(name+'.json')).write_text(json.dumps(data),encoding='utf8')
    row=Store(root).save(upgrade(create('Group',names[2:])),0)
    service=Service(root)
    try:
        for name in names[:2]:
            service.start(dict(name=name))
        service.control(dict(name=names[1],action='toggle'))
        print('Solo states',service.states(dict(dashboard=True))['states'],flush=True)
        plan=service.stand_plan(dict(id=row['id'],action='start'))
        token=plan['id']
        service.stand_execute(dict(plan_id=token,confirm=token))
        service.stand_runtime.jobs[token]['thread'].join(100)
        status=service.stand_status(dict(operation_id=token))
        assert status['state']=='completed',str(status)[-1000:]
        print('Group PASS',status['steps'],flush=True)
        for visit in range(2):
            check_recovery(root,row['id'],names[1],'focus:'+names[2] if windows else 'five')
            if windows:print((root/'focus.log').read_text('utf8').strip().splitlines()[-1],flush=True)
            for n in names:
                assert service.sessions[n]['process'].poll() is None
                assert service.query(n,service.stand_runtime.host.config(n))['running']==(n!=names[1])
            print('PASS manager',visit+1,'5 guests, 1 paused, duplicate selection, hide and restore, QMP after exit',flush=True)
    finally:
        service.close()
        for sess in service.sessions.values():
            child=sess['process']
            if child.poll() is None:child.kill()
            child.wait(10)


if __name__=='__main__':
    if sys.argv[1:] not in (['--live'],['--live','--windows']) or not __debug__:raise SystemExit('Pass --live with assertions enabled')
    tmp=tempfile.TemporaryDirectory(dir=ROOT/'build',prefix='dash-five-')
    try:
        exercise(Path(tmp.name),'--windows' in sys.argv)
    finally:
        # A child PowerShell inventory can briefly retain the manager's working directory.
        for retry in range(31):
            try:
                tmp.cleanup()
                break
            except PermissionError as exc:
                if getattr(exc,'winerror',0)!=32 or retry==30:raise
                time.sleep(.5)
        assert not Path(tmp.name).exists()
        print('PASS temporary directory released')

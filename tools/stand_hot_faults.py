"""Additional live checks, only on the private test_stand_hot_live stand."""
from pathlib import Path
import json
import os
import shutil
import subprocess
import sys
import time
import uuid
from unittest.mock import patch

from build import ROOT,GUI,HIDDEN,compile_program
from test_switch_hot_backend import guest_identity
import vm_hot_network
from vm_switch import SwitchError,alive


def build_dialog(root):
    helper=root/'helper'
    for script in (ROOT/'src/backend').glob('*.py'):
        shutil.copy2(script,helper/script.name)
    compile_program(helper/'HotDialog.exe','HotNetworkDialogTests',
                    [ROOT/'tests/gui/HotNetworkDialogTests.cs'],manifest=GUI/'app.manifest')


def reopen(root,rpc,label):
    request=root/'status.json'
    request.write_text(json.dumps(rpc),encoding='utf8')
    image=root.parent/(label+'.png')
    result=subprocess.run([root/'helper/HotDialog.exe',image,root,sys.executable,request],
                          env=dict(os.environ,QEMUM_APP_DIR=str(root/'helper'),QEMUM_DATA_DIR=str(root)),
                          timeout=45,creationflags=HIDDEN)
    error=Path(str(image)+'.error')
    if error.exists():raise RuntimeError(error.read_text(encoding='utf8'))
    result.check_returncode()
    return json.loads(Path(str(image)+'.json').read_text(encoding='utf-8-sig'))


def wait_until(check,message):
    deadline=time.monotonic()+6
    while not check():
        if time.monotonic()>deadline:raise AssertionError(message)
        time.sleep(.05)


def exercise(root,service,rpc,state,a,b,guest,right,neighbor,initial,report):
    def passed(label):
        report['checks'].append(label)
        print(label,'PASS',flush=True)

    def journal():
        return service.stand_runtime._journal(rpc['id'])

    def request(target,current):
        return dict(rpc,target=target,**{k:current[k] for k in ('run','epoch','operation')})

    manager=service.stand_runtime.host.switch_manager()
    switches=journal()['switches']
    relay=journal()['hot']['relay']
    receipt=root/'stand-runtime/active'/(relay['run_id']+'.relay.json')
    saved=receipt.read_bytes()
    target=switches[b]
    index=len(target['ports'])-1
    def port():
        return manager.status(target)['ports'][index]

    def reject(expected):
        try:service.stand_hot_network(request(b,state))
        except SwitchError as error:
            if expected and expected not in str(error):raise
            report.setdefault('observed_errors',[]).append(str(error))
        else:raise AssertionError('unexpected commit')
        assert service.stand_hot_network(rpc)==state
        assert receipt.read_bytes()==saved and not journal()['hot'].get('intent')
        guest.run('ping -c 1 -W 2 10.38.1.70')

    owner=journal()['hot']['guest']
    other=uuid.uuid4().hex
    manager.claim(target,index,owner,other)
    try:
        reject('port-busy')
        assert port()['claim']==other
    finally:
        manager.claim(target,index,owner,other,release=True)
    passed('busy target preserves owner, receipt and old link')

    # Windows denies File.Replace while a reader omits FILE_SHARE_DELETE.
    with receipt.open('rb'):
        reject('relay-receipt-write-failed')
    wait_until(lambda:not port()['authorized'] and not port()['connected'],'failed target still owned')
    assert not list(receipt.parent.glob(receipt.name+'.*.tmp'))
    passed('locked receipt rollback and release')

    # Both segments have a reachable peer on the same subnet. Keep the guest IP unchanged.
    right.run('ip addr add 10.38.1.71/24 dev eth0')
    guest.run('! ping -c 1 -W 1 10.38.1.71')
    before=reopen(root,rpc,'before')
    assert before==state
    # Exit the controller after the actual pipe reply, before Python can commit its journal.
    crash="""import json,os,sys,vm_hot_network
from vm_backend import Service
send=vm_hot_network.pipe_call
def interrupt(record,command):
    result=send(record,command)
    if command['action']=='relay-move' and result['result']=='applied':os._exit(73)
    return result
vm_hot_network.pipe_call=interrupt
Service(sys.argv[1]).stand_hot_network(json.loads(sys.argv[2]))
"""
    child=subprocess.run([sys.executable,'-B','-X','utf8','-c',crash,root,json.dumps(request(b,state))],
                         cwd=root/'helper',timeout=40,creationflags=HIDDEN)
    assert child.returncode==73,child.returncode
    intent=journal()['hot']['intent']
    recovered=reopen(root,rpc,'recovered')
    assert recovered['operation']==intent['operation'] and recovered['epoch']==state['epoch']+1
    assert recovered['choice']==b and recovered['connected'] and 'intent' not in journal()['hot']
    assert service.stand_hot_network(rpc)==recovered
    passed('controller crash, fresh WinForms dialog and backend reconciliation')
    guest.run('ping -c 1 -W 2 10.38.1.71')
    guest.run('! ping -c 1 -W 1 10.38.1.70')
    neighbor.run('ping -c 1 -W 2 10.38.2.70')
    assert guest_identity(guest)==initial
    assert not manager.status(switches[a])['ports'][0]['authorized']
    passed('same-subnet isolation and unaffected neighbors')

    original=vm_hot_network.pipe_call
    moves=[]
    def lose_reply(record,command):
        result=original(record,command)
        if command['action']=='relay-move':
            moves.append(command['operation'])
            raise SwitchError('test: discarded ACK','connection')
        return result
    with patch.object(vm_hot_network,'pipe_call',side_effect=lose_reply):
        nat=service.stand_hot_network(request('nat',recovered))
    assert nat['choice']=='nat' and nat['connected'] and moves==[nat['operation']]
    assert nat['epoch']==recovered['epoch']+1
    wait_until(lambda:not port()['authorized'],'old port still owned')
    nat_process=journal()['hot']['route']['target']
    assert alive(nat_process)
    passed('discarded ACK reconciled without resending')
    return nat_process

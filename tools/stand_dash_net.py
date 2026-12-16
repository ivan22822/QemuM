"""Interactive Windows-only delta. Runs inside test_stand_hot_live's disposable root."""
import os
import shutil
import subprocess
import sys
import uuid
from build import ROOT,GUI,compile_program
from test_switch_dhcp_live import acquire
from vm_nic_add import request_for


def prepare(root,row,names):
    helper=root/'helper'
    for script in (ROOT/'src/backend').glob('*.py'):
        shutil.copy2(script,helper/script.name)
    compile_program(helper/'VMManager.exe',manifest=GUI/'app.manifest')
    shutil.copy2(GUI/'VMManager.exe.config',helper)
    group=row['switches'][1]
    segment=uuid.uuid4().hex
    group['segments']=[dict(id=segment,name='Blue',vlan=20,ipv4=group.pop('ipv4'))]
    for end in group['members']:end.update(mode='access',segments=[segment])
    row['switches'].append(dict(id=uuid.uuid4().hex,name='C',
        members=[dict(vm=n,nic='aux') for n in names[:2]]))


def exercise(root,service,row,names,guest,neighbor,report):
    name=names[0]
    key=row['id']
    rt=service.stand_runtime
    rpc=dict(id=key,revision=row['revision'])
    def read(nic):
        return service.stand_hot_network(dict(rpc,endpoint=dict(vm=name,nic=nic)))
    def change(old,**args):
        return service.stand_hot_network(dict(rpc,**{k:old[k] for k in
            ('run','epoch','operation','endpoint','cable_epoch')},**args))
    def identity():
        j=rt._journal(key)
        return dict(owner=j['owned'][name]['identity'],relays={k:v['relay']['run_id'] for k,v in j['routes'].items()},
                    mac=read('lan')['mac'],route=read('lan')['choice'],epoch=read('lan')['epoch'])
    def slots():
        return [s for s in service.stand_overview(rpc)['nic_slots'] if s['plan']['vm_id']==name]
    def add(slot,save):
        plan=slot['plan']
        op=uuid.uuid4().hex
        mac=request_for(plan,op)['mac']
        reply=service.stand_nic_add(dict(plan=plan,operation_id=op))
        assert reply['state']=='attached',reply
        if save:
            service.stand_save_slot(dict(id=key,operation_id=op,vm_epoch=plan['vm_epoch'],confirm=mac))
        return mac
    def ping(address):
        guest.run('ping -I eth0 -c 1 -W 2 '+address)
        neighbor.run('ping -c 1 -W 2 10.38.2.70')
    def transition(target,ip,peer,**args):
        before=read('lan')
        after=change(before,target=target,**args)
        assert after['choice']==target and after['connected'] and after['epoch']==before['epoch']+1
        guest.run('ip -4 addr flush dev eth0 scope global')
        acquire(guest,'eth0',ip)
        ping(peer)
        report['checks'].append(dict(label=after['label'],epoch=after['epoch'],lease=ip,peer=peer))
    a,b,c=row['switches']
    assert read('aux')['choice']==c['id']
    down=change(read('aux'),up=False,save=True)
    assert down['cable'] is False
    ping('10.38.1.70')
    assert change(down,up=True)['cable']
    first,second=slots()
    permanent=add(first,True)
    temporary=add(second,False)
    transition(b['segments'][0]['id'],'10.38.2.50','10.38.2.70')
    guest.run('ip addr add 10.38.1.50/24 dev eth0 && ! ping -I eth0 -c 1 -W 2 10.38.1.70')
    before=identity()
    print('Inspect the running dashboard, Access 20 and diagram. Close the manager without changes.',flush=True)
    helper=root/'helper'
    for visit in (1,2):
        print('MainWindow',visit,name,before,flush=True)
        subprocess.run([helper/'VMManager.exe','--root',root,'--python',sys.executable],
            env=dict(os.environ,QEMUM_APP_DIR=str(helper),QEMUM_DATA_DIR=str(root)),check=True,timeout=900)
        assert identity()==before
        ping('10.38.2.70')
        report['checks'].append(dict(manager_visit=visit,**before))
    if report.get('external'):
        transition('external','10.0.2.15','10.0.2.2',allow_external=True)
        # A gateway response alone never counts as Internet reachability.
        guest.run('nslookup example.com 10.0.2.3')
        guest.run('echo nameserver 10.0.2.3 > /etc/resolv.conf && wget -T 8 -q -O /tmp/page https://example.com/ && test -s /tmp/page')
        report['checks'].append('external DNS and HTTPS response (not a TLS trust test)')
    transition('nat','10.0.2.15','10.0.2.2')
    if report.get('external'):
        guest.run('! wget -T 4 -q -O /tmp/blocked https://example.com/')
    else:report['checks'].append('external DNS/HTTPS skipped by request')
    transition(a['id'],'10.38.1.50','10.38.1.70')
    removal=slots()[0]['remove']['plan']
    reply=service.stand_nic_remove(dict(plan=removal,operation_id=uuid.uuid4().hex,confirm=permanent))
    assert reply['state']=='detached',reply
    assert slots()[1]['adapters'][0]['mac']==temporary
    report['checks'].append(dict(permanent=permanent,temporary=temporary,removed_until_shutdown=True))
    return permanent,temporary

import json
import sys

vm = 'Alpine'
stand = dict(id='test', name='Lab', members=[vm], revision=1, switches=[])
nic = dict(plan=dict(vm_id=vm), state='cleanup_pending')
for line in sys.stdin:
    call = json.loads(line)
    cmd = call['command']
    result = {'states': {vm:'running'}, 'list':dict(rows=[dict(name=vm,data=dict(label=vm,ram_mb=192,cores=1))]),
              'stand_list':dict(rows=[stand]),'stand_overview':dict(nic_hotplug=nic)}.get(cmd,{})
    if open('mode').read() == 'route:b':
        with open('rpc','a') as log:
            print(cmd,file=log)
        if cmd == 'stand_overview':
            result = dict(hot_route=dict(connected=True, epoch=2, run='same', operation='once',
                          endpoint=dict(vm=vm,nic='lan'),choice='b',
                          targets=[dict(id='a',name='A'),dict(id='b',name='B')]))
    ok = True
    if cmd == 'logs' and nic['state']=='available':
        result = dict(events=[dict(text='Временная карта · удалена')])
    if cmd == 'stand_nic_options':
        with open('calls','a') as f: f.write('x')
        result = dict(action='recover',vm=vm,network='B',slot='rp1',phase='device_absent',operation_id='pending')
    if cmd == 'stand_nic_recover':
        assert call['args']==dict(id='test',operation_id='pending',confirm='pending')
        with open('calls','a') as f: f.write('r')
        ok = open('mode').read() != 'refuse'
        if ok: nic['state']='available'
        result = dict(state='detached')
    print(json.dumps(dict(id=call['id'],ok=ok,result=result,error='Тестовый отказ')),flush=True)

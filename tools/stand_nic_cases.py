"""Selected NET-03 acceptance checks on the disposable Alpine stand only."""
import json
from contextlib import ExitStack
from time import monotonic
from unittest.mock import patch
from uuid import uuid4

from vm_nic_add import Addition, request_for
from vm_nic_hotplug import NicConflict
from vm_stand_runtime import Conflict
from vm_nic_remove import Removal

CASES = ('T03', 'T04', 'T05', 'T06', 'T07', 'T08', 'T09', 'T10')


def denied(action, reason, error=NicConflict):
    try:
        action()
    except error as exc:
        assert reason in str(exc), str(exc)
    else:
        raise AssertionError('Expected refusal: ' + reason)


def run_cases(root, service, rpc, names, guest, right, initial, identity, report):
    runtime = service.stand_runtime
    key, name = rpc['id'], names[0]
    plan = service.stand_overview(rpc)['nic_hotplug']['plan']
    assert plan['vm_id'] == name and plan['slot'] == 'rp1'
    journal = lambda: runtime._journal(key)
    switch = journal()['switches'][plan['network_id']]
    manager = runtime.host.switch_manager()
    idx = plan['port_id']
    port = lambda: manager.status(switch)['ports'][idx]
    profile = root / 'machines' / (name + '.json')
    saved = profile.read_bytes()
    path = root / 'stand-runtime' / (key + '.json')

    def request():
        return dict(plan=plan, operation_id=uuid4().hex)

    def free():
        status = port()
        assert not any(status.get(k) for k in ('claim', 'connected', 'authorized')), status
        info = service.stand_overview(rpc)['nic_hotplug']
        assert info['state'] == 'available' and not info['adapters'] and info['plan'] == plan

    def cycle(req, delayed=False):
        state = service.stand_overview(rpc)['nic_hotplug']
        assert state['state'] == 'attached' and len(state['adapters']) == 1
        mac = request_for(plan, req['operation_id'])['mac']
        assert state['adapters'][0]['mac'] == mac and port()['claim'] == req['operation_id']
        guest.run('for i in 1 2 3 4 5; do grep -l '+mac+' /sys/class/net/*/address > /tmp/added && break; sleep 1; done; test -s /tmp/added')
        guest.run('d=$(cut -d/ -f5 /tmp/added); ip link set "$d" up && ip addr add 10.38.2.90/24 dev "$d" && ping -I "$d" -c 1 -W 2 10.38.2.70')
        right.run('ping -c 1 -W 2 10.38.2.90')
        assert identity(guest) == initial
        removal = dict(plan=state['remove']['plan'], confirm=mac, operation_id=uuid4().hex)
        if delayed:
            # Inject the error and timeout at the event boundary. The guest and switch stay live.
            with patch.object(Removal, 'unplug', return_value='DEVICE_UNPLUG_GUEST_ERROR'):
                refused = service.stand_nic_remove(dict(removal, operation_id=uuid4().hex))
                assert refused['state'] == 'refused', refused
            assert port()['claim'] == req['operation_id']
            guest.run('ping -c 1 -W 2 10.38.2.70')
            with patch.object(Removal, 'unplug', side_effect=TimeoutError('test: delayed submission')):
                waiting = service.stand_nic_remove(removal)
                assert waiting['state'] == 'removal_pending', waiting
            assert port()['claim'] == req['operation_id'] and port()['connected']
            guest.run('ping -c 1 -W 2 10.38.2.70')
            # Deliver the single deferred command to the verified temporary guest.
            worker = Removal(runtime, removal)
            current = journal()
            op = removal['operation_id']
            assert current['nic_pending'] == op
            worker.load(current, current['nic_operations'][req['operation_id']])
            worker.assert_attached()
            assert worker.unplug() == 'DEVICE_DELETED'
            result = service.stand_nic_recover(dict(id=key, operation_id=op, confirm=op))
        else:
            result = service.stand_nic_remove(removal)
        assert result['state'] == 'detached', result
        guest.run('! grep -q '+mac+' /sys/class/net/*/address && ! ip route | grep -q 10.38.2.0')
        free()
        return mac

    def fault(kind, record):
        req = request()
        op = req['operation_id']
        original = Addition.query
        trace = []
        record['commands'][kind] = trace
        locked = []
        with ExitStack() as stack:
            def query(worker, cmd, args=None):
                if worker.op != op:
                    return original(worker, cmd, args)
                if cmd == 'device_add':
                    if kind == 'before':
                        raise TimeoutError('test: request not delivered')
                    if kind == 'reject':
                        args = dict(args, bus='absent-test-bus')
                if cmd in ('netdev_add', 'device_add', 'netdev_del'):
                    trace.append(cmd)
                value = original(worker, cmd, args)
                if cmd == 'device_add':
                    if kind == 'after':
                        raise TimeoutError('test: response not delivered')
                    if kind == 'locked':
                        locked.append(stack.enter_context(path.open('rb')).read())
                return value
            stack.enter_context(patch.object(Addition, 'query', query))
            if kind == 'reject':
                result = service.stand_nic_add(req)
                assert result['state'] == 'rejected' and 'QMP device_add failed:' in result['reason'], result
                assert trace == ['netdev_add', 'device_add', 'netdev_del'], trace
                free()
                return
            denied(lambda: service.stand_nic_add(req), 'Исход NIC неизвестен')
            if kind == 'locked':
                assert locked and path.read_bytes() == locked[0]
        assert trace == (['netdev_add'] if kind == 'before' else ['netdev_add', 'device_add'])
        assert journal()['nic_pending'] == op and port()['claim'] == op
        denied(lambda: service.stand_nic_add(request()), 'Сначала сверь')
        if record['case']=='T08' or (kind=='locked' and 'T08' in report['nic_cases']):
            from test_nic_recovery_gui import check_recovery
            output=root/'recovered.json'
            output.unlink(missing_ok=True)
            check_recovery(root,key,name,'pending:'+op)
            result=json.loads(output.read_text(encoding='utf-8-sig'))
            record.setdefault('new_manager',[]).append(dict(failure=kind,state=result['state']))
        else:
            result = service.stand_nic_recover(dict(id=key, operation_id=op, confirm=op))
        assert result['state'] == ('rejected' if kind == 'before' else 'attached'), result
        assert service.stand_nic_add(req) == result
        if kind != 'before':
            record['macs'].append(cycle(req))

    for case in report['nic_cases']:
        started = monotonic()
        record = dict(case=case, passed=False, commands={}, macs=[], slot='rp1', port=idx)
        report['checks'].append(record)
        try:
            free()
            if case == 'T03':
                for _ in range(2):
                    req = request()
                    assert service.stand_nic_add(req)['state'] == 'attached'
                    record['macs'].append(cycle(req))
            elif case == 'T04':
                owner = journal()['owned'][names[-1]]['identity']
                claim = uuid4().hex
                manager.claim(switch, idx, owner, claim)
                try:
                    denied(lambda: service.stand_nic_add(request()), 'Порт уже занят')
                    assert port()['claim'] == claim
                finally:
                    manager.claim(switch, idx, owner, claim, release=True)
                duplicate = dict(plan=plan, operation_id=initial[0].replace(':','')[-6:] + uuid4().hex[6:])
                denied(lambda: service.stand_nic_add(duplicate), 'MAC уже задан')
            elif case == 'T05':
                fault('reject', record)
            elif case == 'T06':
                record['scope'] = 'simulated guest refusal and timeout; delayed real QMP unplug'
                req = request()
                assert service.stand_nic_add(req)['state'] == 'attached'
                record['macs'].append(cycle(req, delayed=True))
            elif case in ('T07','T08'):
                record['scope'] = 'injected transport failures around device_add'
                fault('before', record)
                free()
                if case=='T07' or 'T09' not in report['nic_cases']:
                    fault('after', record)
            elif case == 'T09':
                with path.open('rb') as handle:
                    before = handle.read()
                    try:
                        service.stand_nic_add(request())
                    except PermissionError as exc:
                        assert exc.winerror in (5, 32, 33)
                    else:
                        raise AssertionError('journal replace unexpectedly succeeded')
                    assert path.read_bytes() == before
                free()
                fault('locked', record)
            elif case == 'T10':
                stale = dict(plan=dict(plan, run_id=uuid4().hex), operation_id=uuid4().hex)
                denied(lambda: service.stand_nic_add(stale), 'Запуск или сеть стенда изменились', Conflict)
                epoch = plan['vm_epoch']
                changed = ('0' if epoch[0] != '0' else '1') + epoch[1:]
                old_vm = dict(plan=dict(plan, vm_epoch=changed), operation_id=uuid4().hex)
                denied(lambda: service.stand_nic_add(old_vm), 'План NIC устарел')
                record['scope'] = 'mismatched switch run and VM epoch; actual stop checked separately'
            else:
                raise ValueError(case)
            free()
            assert profile.read_bytes() == saved and identity(guest) == initial
            guest.run('ping -c 1 -W 2 10.38.1.70')
            record.update(passed=True, primary_unchanged=True, port_free=True, profile_unchanged=True)
            print(case, 'PASS', flush=True)
        finally:
            record['seconds'] = round(monotonic()-started, 2)
    return request()


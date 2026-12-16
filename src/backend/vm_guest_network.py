"""Explicit MAC-scoped QGA reads and a single opt-in guest helper, never a shell."""
import base64
import ipaddress
import re
import time
from vm_nic_hotplug import epoch,vm_guard
from vm_snapshot_agent import AgentChannel

HELPER='/usr/local/libexec/qemum-renew-dhcp4'


class NetworkAgent(AgentChannel):
    required={'guest-info','guest-sync-delimited','guest-network-get-interfaces'}

    def call(self,command,arguments=None,prefix=False):
        if command=='guest-exec':
            if (not self.required.union({'guest-exec','guest-exec-status'})<=self.enabled
                    or arguments.get('path')!=HELPER or set(arguments)!={'path','arg','capture-output'}
                    or len(arguments['arg'])!=1 or not valid_mac(arguments['arg'][0])):
                raise ValueError('Гостевой механизм DHCP не подтверждён.')
        elif command=='guest-exec-status':
            if set(arguments)!={'pid'} or type(arguments['pid']) is not int:raise ValueError('Нет ID помощника.')
        elif command not in self.required:raise ValueError('Недопустимый запрос агента.')
        return self._exchange(command,arguments,prefix)

    def addresses(self,mac):
        matches=[n for n in self.call('guest-network-get-interfaces')
                 if (n.get('hardware-address') or '').lower()==mac]
        if len(matches)!=1:raise ValueError('Агент не подтвердил единственный интерфейс с этим MAC.')
        return [str(ipaddress.IPv4Address(x['ip-address'])) for x in matches[0].get('ip-addresses',[])
                if x['ip-address-type']=='ipv4']

    def renew(self,mac):
        job=self.call('guest-exec',{'path':HELPER,'arg':[mac],'capture-output':True})
        deadline=time.monotonic()+8
        while time.monotonic()<deadline:
            result=self.call('guest-exec-status',dict(pid=job['pid']))
            if not result.get('exited'):
                time.sleep(.2)
                continue
            if (result.get('exitcode')!=0 or result.get('out-truncated') or
                    base64.b64decode(result.get('out-data',''),validate=True)!=('requested '+mac+'\n').encode()):
                raise ValueError('Нет подтверждения DHCP. Проверь тип адреса и гостевой помощник.')
            return
        raise ValueError('Ответ помощника потерян. Проверь IP без повтора обновления.')


def valid_mac(mac):
    return isinstance(mac,str) and re.fullmatch('(?:[0-9a-f]{2}:){5}[0-9a-f]{2}',mac)


def query(service,args):
    from vm_runtime import vm_lock
    import vm
    name=service.name(args)
    mac=str(args.get('mac','')).lower()
    renew=args.get('renew')
    if not valid_mac(mac) or type(renew) is not bool or (renew and str(args.get('confirm')).lower()!=mac):
        raise ValueError('Подтверди MAC выбранной карты.')
    host=service.stand_runtime.host
    with vm_lock(vm.ROOT,name):
        vm_guard(vm.ROOT,name)
        data=host.config(name)
        owner=host.identity(name,data)
        if not owner or epoch(owner)!=args.get('vm_epoch'):raise ValueError('Запуск изменился.')
        if not data.get('guest_agent_enabled'):
            raise ValueError('Нет Guest Agent. Выбери «Инструкции без агента».')
        if renew and data.get('guest_network_helper')!='networkd-v1':
            raise ValueError('Гостевой помощник не включён. Используй «Инструкции без агента».')
        network=service.query(name,data,'human-monitor-command',{'command-line':'info network'})
        if not isinstance(network,str) or network.lower().count(mac)!=1:
            raise ValueError('QEMU не подтвердил уникальный MAC.')
        agent=NetworkAgent(data.get('guest_agent_port'),owner['pid'],owner['created'])
        try:
            addresses=agent.addresses(mac)
            if renew:
                if len(addresses)!=1 or host.identity(name,data)!=owner:
                    raise ValueError('Нет однозначной текущей конфигурации DHCP.')
                agent.renew(mac)
                addresses=agent.addresses(mac)
            if host.identity(name,data)!=owner:raise ValueError('Запуск изменился.')
            message=('Обновление запрошено. ' if renew else '')+'QGA IPv4: '+(', '.join(addresses) or 'не назначен')
            service.guest_addresses[name,mac]=(epoch(owner),time.time(),addresses)
            service.event(name,mac+' · '+message)
            return dict(message=message,addresses=addresses,reachable=None)
        finally:agent.close()

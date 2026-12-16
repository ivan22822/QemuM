#!/usr/bin/python3 -I
"""Optional guest-only helper for systemd-networkd. Decline static or ambiguous IPv4."""
import json
from pathlib import Path
import re
import subprocess
import sys


def candidate(rows,mac,lease):
    matches=[x for x in rows if x.get('address')==mac]
    if len(matches)!=1:return None
    row=matches[0]
    addresses=[a for a in row['addr_info'] if a['family']=='inet']
    if len(addresses)!=1 or addresses[0].get('dynamic') is not True:return None
    index=row['ifindex']
    if type(index) is not int or index<=0:return None
    fields=dict(line.split('=',1) for line in lease(index).splitlines() if '=' in line)
    if fields.get('ADDRESS')!=addresses[0]['local'] or not fields.get('SERVER_ADDRESS'):return None
    return index


def main(mac):
    if not re.fullmatch('(?:[0-9a-f]{2}:){5}[0-9a-f]{2}',mac):return 2
    def read():
        rows=json.loads(subprocess.check_output(['/usr/sbin/ip','-j','address','show'],timeout=2))
        return candidate(rows,mac,lambda i:Path('/run/systemd/netif/leases/'+str(i)).read_text())
    index=read()
    if not index or read()!=index:return 3
    subprocess.run(['/usr/bin/networkctl','renew',str(index)],check=True,timeout=4,stdout=subprocess.DEVNULL)
    print('requested '+mac)
    return 0


if __name__=='__main__':sys.exit(main(sys.argv[1]))

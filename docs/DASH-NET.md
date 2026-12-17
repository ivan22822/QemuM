# Running machines and stand networks

[Русский](DASH-NET.ru.md) · Inline dashboard. Vertical tabs show the VM state and library ID. The selected adapter lists the DHCP lease separately from the guest address.

After QMP confirms startup, the dashboard opens one tab per library ID. An explicit launch restores a minimized manager. Reopening a running or paused machine selects its existing tab. Group starts list unconfirmed machines without opening empty tabs. Ctrl+Tab and Ctrl+Shift+Tab traverse tabs. Ctrl+W hides a tab. Closing the window keeps the VMs running. Use **Открыть дашборд** to restore running and paused guests. Console brings the existing QEMU display to the front. Headless guests have no display window. Edit ISO for the next boot.

Ctrl+1–9 selects tabs in display order. Drag within the pinned or unpinned group. Hover for the ID, stand, status and profile. **Обзор** lists all running VMs, including hidden tabs. Select a card to return to its VM. Optional previews use Windows desktop composition for fully visible cards with a QEMU window. Previews default to off and are never saved to disk.

Power off once and start from the manager. A guest reboot cannot change the PCI layout. TCG, WHPX and automatic profiles prepare eight slots including boot adapters in both standalone and stand launches. Guest interface names may change. The dashboard can add, remove, restore and replace VirtIO, e1000e, e1000 or rtl8139. Install the guest driver first. Replacement keeps the MAC. Removal reserves the backend and ports for restoration. Keep console access before disconnecting the last channel. Manual topologies, custom device options and foreign devices remain manual. The legacy rp1/rp2 workflow is separate.

Stand switching requires a unique explicit MAC and a plain or Access switch. Available targets depend on the 64-port limit. No trunk targets are offered. The relay can block frames in both directions while guest carrier stays up. Standalone cable changes last until shutdown. Changing standalone NAT reconnects the device. Check link state after replacement.

Switching subnets can break TCP/SSH sessions. Outbound NAT requires confirmation. Only compatible loopback TCP/UDP rules for the default guest are carried over. Switch and isolated NAT routes suspend forwarding. A gateway response alone does not demonstrate Internet reachability.

Choose current boot or save for this stand. Stand preferences live in its journal. Standalone VM files are unchanged. Saved NIC choices in nic-runtime are scoped to a VM and stand. Changes to disks, NIC definitions or launch arguments can invalidate those choices. If writing fails, retry only the save for that MAC in the same VM session. On a neighboring VM, **Перейти к сверке** opens the VM that owns the pending operation. Reconcile an unknown outcome before issuing any new command. Pending NIC changes block route and cable edits. Refresh the guest address after switching. If persistence fails after a hotplug operation, save the individual card again without repeating the device change. Reopen the same stand after a manager restart. Never manually start a second relay.

A switch lease (bounded sample of six per segment), a timestamped Guest Agent IPv4 reading and reachability are independent. Refresh the reading after a move. Reads need guest_agent_enabled and a dedicated guest_agent_port. Optional renewal requires guest_network_helper="networkd-v1", a trusted root-owned copy of tools/guest_renew_dhcp4.py installed as /usr/local/libexec/qemum-renew-dhcp4 (0755), Python 3, iproute2, systemd-networkd and already permitted QGA guest-exec and guest-exec-status. Keep guest policy intact. Only the fixed helper and selected MAC are sent. It checks a single dynamic IPv4 against the local lease twice. Unknown, mixed or static addressing blocks renewal. Verify the resulting address again.

Without QGA use ip -br link, ip -4 addr and ip route. Match the MAC. Use networkctl renew INTERFACE only on networkd DHCP interfaces. On Windows check ipconfig /all before ipconfig /renew "Adapter name". Preserve static addresses. Check a peer, DNS and HTTPS separately.

## Matrix

| Guest | QEMU / acceleration | Bus and device | Driver | Switch / cable / add / remove |
|---|---|---|---|---|
| Alpine virt 3.24.3 | 11.1.0 TCG, Windows build 26100 | q35 PCIe VirtIO | virtio_net | Four VMs, independent cable, Access 20, both NAT modes, DNS and HTTPS on external NAT, two extra cards, live removal and cold restore of the saved MAC. No QGA or WHPX claim. |
| Alpine virt 3.24.3 | 11.1.1 TCG | q35 PCIe VirtIO | virtio_net | Prior single-route and single-slot tests only. All four combined checks pending |
| Alpine virt 3.24.3 | 11.1.1 WHPX, Windows build 26300 | q35 PCIe and PCI | versions unrecorded | NET-06 passed on a standalone VM and a two-VM stand. See below for coverage. |
| Kali 6.19.14 | 11.1.1 TCG and WHPX | q35 PCIe and PCI | virtio_net, e1000e, e1000, 8139cp | All four added and removed, IPv4 observed. Switching and cable not tested on this guest. |
| Windows 10.0.26100 | 11.1.1 WHPX | q35 PCIe and PCI | NetKVM, Intel and Realtek | DHCP and removal confirmed for all four models. Switching and cable not tested on this guest. |
| Alpine standard 3.24.3 | 11.1.0 TCG | q35 PCI | 8139cp | Bidirectional traffic on a hot-added RTL8139 in Access VLAN 20, isolated NAT and cold restore. |

Record each exact image, bus, driver, access policy, tests, cleanup and evidence before enabling another combination.

## NET-06

TCG, QEMU 11.1.0, Alpine virt 3.24.3. Standalone and stand runs covered eight cards, VLAN 20 and isolated NAT. Only PCI enumeration was verified for rtl8139 without a guest driver. The same scenarios passed on WHPX with QEMU 11.1.1 and Windows host build 26300. Windows on TCG and RTL8139 traffic on WHPX remain unverified.

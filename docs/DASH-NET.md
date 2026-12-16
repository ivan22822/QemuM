# Running machines and stand networks

[Русский](DASH-NET.ru.md) · Build 10 + Windows media. Vertical tabs show the VM state and library ID. The selected adapter lists the DHCP lease separately from the guest address.

After QMP confirms startup, the dashboard opens one tab per library ID. Ctrl+Tab and Ctrl+Shift+Tab traverse tabs. Ctrl+W hides a tab. Closing the window keeps the VMs running. Use **Открыть дашборд** to restore running and paused guests. Console brings the existing QEMU display to the front. Headless guests have no display window. Edit ISO for the next boot.

Use a normal stand start for automatic preparation. Switching requires a unique explicit MAC, TCG, VirtIO and a plain or Access switch. Available targets depend on the 64-port limit. No trunk targets are offered. The relay can block frames in both directions while keeping the route and device. The guest carrier indicator can stay up. Up to two extra cards use dedicated plain-switch ports and rp1/rp2, without custom PCIe topology. Their network stays fixed. Confirm the exact MAC and an alternate management path before removal. Boot and foreign devices still require shutdown.

Switching subnets can break TCP/SSH sessions. Outbound NAT requires confirmation. Only compatible loopback TCP/UDP rules for the default guest are carried over. Switch and isolated NAT routes suspend forwarding. A gateway response alone does not demonstrate Internet reachability.

Choose current boot or save for this stand. Stand preferences live in its journal. Standalone VM files are unchanged. Saved extra cards are attached through QMP on the next stand boot with their original MAC. If writing fails, retry only the save in this session. Reconcile an unknown outcome before issuing any new command. Reopen the same stand after a manager restart. Never manually start a second relay.

A switch lease (bounded sample of six per segment), a timestamped Guest Agent IPv4 reading and reachability are independent. Refresh the reading after a move. Reads need guest_agent_enabled and a dedicated guest_agent_port. Optional renewal requires guest_network_helper="networkd-v1", a trusted root-owned copy of tools/guest_renew_dhcp4.py installed as /usr/local/libexec/qemum-renew-dhcp4 (0755), Python 3, iproute2, systemd-networkd and already permitted QGA guest-exec and guest-exec-status. Keep guest policy intact. Only the fixed helper and selected MAC are sent. It checks a single dynamic IPv4 against the local lease twice. Unknown, mixed or static addressing blocks renewal. Verify the resulting address again.

Without QGA use ip -br link, ip -4 addr and ip route. Match the MAC. Use networkctl renew INTERFACE only on networkd DHCP interfaces. On Windows check ipconfig /all before ipconfig /renew "Adapter name". Preserve static addresses. Check a peer, DNS and HTTPS separately.

## Matrix

| Guest | QEMU / acceleration | Bus and device | Driver | Switch / cable / add / remove |
|---|---|---|---|---|
| Alpine virt 3.24.3 | 11.1.1 TCG | q35 PCIe VirtIO | virtio_net | Prior single-route and single-slot tests only. All four combined checks pending |
| Alpine virt | record version, WHPX | q35 PCIe VirtIO | record version | pending / pending / pending / pending |
| Kali | record version, TCG then WHPX separately | q35 PCIe VirtIO | record kernel and driver | pending / pending / pending / pending |
| Windows | record version, TCG then WHPX separately | q35 PCIe VirtIO | record NetKVM version | pending / pending / pending / pending |
| Each guest separately | record version and accelerator | e1000 PCI, e1000e PCIe separately | record actual driver | unqualified, hot controls gated |

Record each exact image, bus, driver, access policy, tests, cleanup and evidence before enabling another combination.

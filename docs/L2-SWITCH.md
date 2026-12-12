# QemuM virtual L2 switch

[Temporary network adapter guide (experimental)](NIC-HOTPLUG.md)

[Русский](L2-SWITCH.ru.md) · [Labs guide in Russian](STANDS.md)

The local switch connects selected VM adapters in a lab to a shared Ethernet network. It runs on the Windows host, carrying frames between QEMU and the switch over TCP connections bound to `127.0.0.1`. Each switch instance forms a separate broadcast domain. Two guests with addresses in the same subnet are enough for a basic connectivity check.

![Lab network topology and connection status](screenshots/stand-network.png)

## Choose a network mode

| Mode | Purpose |
| --- | --- |
| Local switch | Shared Ethernet network for several VMs on one host |
| TCP | Direct connection between two adapters |
| MCAST | Shared network over UDP multicast. Availability depends on the QEMU build and environment |
| NAT | Separate QEMU adapter for reaching networks through the host |
| TAP or bridge | Access to an external network through a separately configured host interface |

The switch forwards Ethernet frames. It provides no built-in DHCP, routing, or NAT. Keep a separate NAT adapter for internet access. A guest can run a DHCP server or router if the lab needs one.

## Set up and start a lab

1. Create a lab with two VMs. Open **Network and connections (Сеть и соединения) → Switches (Коммутаторы)** in the lab card. Add a shared network and select an existing VM adapter on each machine. Members of the same network need distinct MAC addresses. Each adapter can belong to only one lab connection.
2. Keep any separate NAT adapter for internet access and select a different adapter for the shared network. Use **Adapters (Адаптеры)** to review assignments. Select **Save lab (Сохранить стенд)**.
3. Review the launch plan. It shows members, temporary ports, retained NAT adapters, and startup order. The switch brings up its listeners before starting the first VM. Guest startup order and readiness conditions are configured separately.
4. Identify the shared-network interface inside each guest by MAC. For example, assign `192.168.77.11/24` to the first guest and `192.168.77.12/24` to the second. Choose an unused subnet for your lab. Leave the gateway blank on this interface when the segment is isolated.
5. Ping in both directions from the guests. If ICMP is filtered, check the ARP or neighbor table and try a TCP connection to a known service on the other guest. For IPv6, start by checking the guest addresses and neighbor tables.

## Managed VLANs

In **Network and connections → Switches → VLAN segments**, add named VLANs and apply them to the draft. The initial switch to managed mode assigns existing members to Access on the first segment. Use the VLAN button next to each adapter to choose a different Access segment or configure a tagged-only Trunk. Save the lab after editing the draft. Stop a running lab before saving topology changes.

Managed switches learn MAC addresses and flood frames within each VLAN. Access ports carry one segment and strip its tag on egress. Trunk ports preserve tags for their allowed VLANs. Lab schema 5 stores the named segments and port assignments. Existing transparent switches remain transparent until converted explicitly.

## Move a running Access port

Open the saved lab and select **Live VLAN change** next to its Access adapter. Choose another segment on the same local switch. The VM keeps its adapter and MAC, and the saved lab changes after the switch confirms the new assignment. The guest may need to renew its DHCP lease or change a static IP when the subnet changes. Refresh network status to reconcile an interrupted move.

## Frame forwarding

The QEMU socket stream carries a four-byte network-order length followed by an Ethernet frame. The switch assembles the header and body across TCP reads. Frames from 14 to 65,535 bytes fit the transport. Configure the guest interface MTU inside the guest.

On arrival, the switch learns the source unicast MAC and its port. Known unicast goes to the learned destination port. Unknown unicast, broadcast, and multicast are forwarded to the other connected ports. Disconnecting a port removes its entries. A repeated source MAC on another port moves the entry. TCP peer authorization and MAC learning serve different purposes.

ARP, IPv4, IPv6, and DHCP frames retain their payload. In transparent mode, VLAN tags pass through and the switch shares one MAC table and flooding scope. Managed mode separates forwarding by VLAN.

Each port has its own reader, writer, and outbound queue. A full queue drops frames for the congested destination. The core limits each queue to 64 frames and the MAC table to 4,096 entries. Timeouts and ingress limits protect resources. These are implementation limits. Throughput depends on workload and environment.

## Architecture and lifecycle

| Component | Responsibility |
| --- | --- |
| WinForms GUI | Edit topology and show the launch plan and status snapshot |
| Python service | Validate the lab schema and revision, reserve ports, start the switch, and reconcile process ownership |
| QemuM.Switch.exe | Open loopback listeners, authorize connections, and forward Ethernet using the `LocalSwitch` core |
| QEMU | Connect the selected guest adapter to its TCP port. Other adapters, including NAT, retain their backends |
| Guest OS | Configure addresses, routes, network services, and filtering |

**Frame path:** VM A adapter → host TCP → switch → host TCP → VM B adapter. **Control:** the GUI calls the Python service, which manages and queries the switch through a restricted local Windows named pipe. QMP controls and verifies QEMU. Ethernet frames travel on the TCP sockets.

Lab schema 4 stores a `switches` list. Each network has an `id`, a `name`, and `members`, with each member identifying a `vm` and `nic`. The limits are 32 local networks and 2–64 members per network. Startup order is stored separately. At launch the service builds the effective configuration in memory. Standalone VM JSON remains as saved. Lab copies get their own network IDs.

The controller verifies the switch PID, creation time, executable path, hash, and run ID. It also checks the actual owner of each TCP connection against the authorized QEMU process. Listeners bind to loopback only. These controls are intended for local labs. Host administrators remain outside that trust boundary, and Ethernet addresses are not authenticated.

The switch keeps running after the manager closes while authorized owners are alive. When the manager reopens, it reconciles their state. If the switch exits while guests are running, shut down the members normally, reconcile the lab, and build a new plan. Application updates are blocked while the switch holds its active marker.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Switch ready, QEMU disconnected | Verify that the VM is running, the plan is current, and the intended adapter was selected. Review the port events |
| QEMU connected, guest unreachable | Check the interface MAC and link state, IP address and prefix, ARP or neighbor table, guest firewall, and listening service |
| Guest has no address | Configure an address manually or check the lab's own DHCP server |
| Internet access disappeared | Check the separate NAT adapter and the guest's default route |
| MAC entries move or traffic drops | Check for duplicate MAC addresses, dropped frames, and queue events |
| Switch failed while guests are running | Shut down the members, reconcile the lab, and build a new plan. A port number alone cannot establish process ownership |

The **Status (Состояние)** tab and shared-network diagnostics show connections, received, sent and dropped frames, rejected connections, the number of learned MAC addresses, and recent event categories. A single flooded frame can result in several successful sends. The QEMU connection confirms the transport. Verify IP connectivity inside the guests. The diagnostics export redacts names and addresses. Review the report before sharing it.

A [historical run with three Alpine/TCG guests](L2-SWITCH-LIVE-RESULTS.md) verified IPv4, IPv6, ARP, broadcast, and TCP transfer on Windows 11 with QEMU 11.1.1. Coverage for other guest systems, accelerators, and QEMU builds remains open. Lab DHCPv4 passed local Windows acceptance. Live moves between switches and QEMU user-mode NAT are under development. An Alpine prototype retained the same virtual NIC and MAC across A → B → NAT → A. It renewed DHCP explicitly and checked only the local NAT gateway. The experimental stand action prepares one virtio-net-pci adapter on a non-VLAN switch. A reserved port must acknowledge the move before the old route is closed. The selection lasts for the running session. A Windows run through the QemuM backend with four Alpine guests passed all three moves, including peer pings, a local NAT gateway ping and recovery after recreating the stand runtime. A separate Windows run verified rollback on a busy port and a locked receipt, same-subnet isolation, recovery in a fresh dialog and backend after a controller crash, lost reply handling without duplicate moves, and NAT shutdown. Restarting the full desktop application remains unverified. Save general topology edits with the affected VMs stopped.

[Technical contract in Russian](L2-SWITCH-CONTRACT.md) · [QemuM architecture in Russian](architecture.md)

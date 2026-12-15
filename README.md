<div align="center">

# QemuM

**QEMU manager for Windows 10 and 11 x64**

Run individual virtual machines or complete multi-VM labs, manage their networks, and return to saved states.

[Download installer](https://github.com/ivan22822/QemuM/releases/download/v0.1.0-alpha.7/QemuM-0.1.0-alpha.7-Setup.exe) · [Releases](https://github.com/ivan22822/QemuM/releases/tag/v0.1.0-alpha.7) · [User guide in Russian](docs/ALPHA-GUIDE.md) · [Русский](README.ru.md)

</div>

![A lab with three virtual machines in QemuM](docs/screenshots/workspace.png)

## Features

| Area | What you can do |
| --- | --- |
| **Virtual machines** | Configure CPU, memory, disks, ISO images, and QEMU arguments. Start, pause, and shut down VMs through QMP. |
| **Labs** | Group VMs into a lab, define boot order and delays, and inspect the execution plan and operation log. |
| **Networking** | Connect adapters through a local L2 switch, TCP links, or multicast. The topology shows lab members and QEMU connection status. |
| **[VirtualBox migration](docs/VIRTUALBOX-MOVE.md)** | Preview a powered-off machine, standalone VDI or supported OVF/OVA export and create independent QCOW2 disks. |
| **Snapshots** | Create and restore disk snapshots, or export an independent ZIP copy or restore one through the Service menu. Full state with RAM is available for tested TCG configurations. |
| **Configuration transfer** | Starting with build 7, use Service → Configuration Copies to import or export JSON for one VM or the whole library. Configs retain references to disks and ISOs. |

## Quick start

1. Download and run the [Windows x64 installer](https://github.com/ivan22822/QemuM/releases/download/v0.1.0-alpha.7/QemuM-0.1.0-alpha.7-Setup.exe). Setup uses a detected QEMU installation or offers to install it.
2. Create a VM and select a disk or ISO. For WHPX hardware acceleration, enable firmware virtualization and the Windows Hypervisor Platform feature. Software acceleration through TCG is also available.
3. For a lab, switch to lab mode, add VMs, and open the network editor. Configure addresses in the guests and verify connectivity from within their operating systems.

Use **↑ / ↓** to select a VM or lab, **Enter** to start it, and **Esc** to close a dialog. Open **Service → Updates** for new builds. If the manager fails to start, use the QemuM recovery shortcut in the Start menu. [Installation and recovery guide in Russian](docs/ALPHA-GUIDE.md)

## Interface

The screenshots show the Russian-language interface.

| VM settings | Snapshots |
| --- | --- |
| ![CPU, memory, display, and launch profile](docs/screenshots/machine-settings.png) | ![Snapshot list and disk snapshot details](docs/screenshots/snapshots.png) |

![Lab network topology and connection status](docs/screenshots/stand-network.png)

## Alpha limitations

- The switch passes VLAN tags through. VLAN isolation and live NIC switching remain planned.
- The topology shows QEMU connection status. Verify IP reachability from within the guests.
- RAM snapshots are disabled for the tested WHPX configuration. The alpha installer is distributed without a publisher signature. [Snapshot limits in Russian](docs/SNAPSHOTS.md)

## Build and documentation

Local builds require Windows, .NET Framework 4.x with `csc.exe`, and Python 3.12+. QEMU is required to run VMs and integration checks.

```powershell
python tools/build.py
.\build\app\VMManager.exe
```

`src/gui/` contains the WinForms interface, `src/backend/` the Python and QMP service, `src/switch/` the local switch, and `src/launcher/` setup and updates. Run `python tools/test.py` for unit tests, add `--gui` for interface tests, or use `--qemu` for integration checks with disposable TCG guests.

[Labs](docs/STANDS.md) · [Virtual L2 switch](docs/L2-SWITCH.md) · [Snapshots](docs/SNAPSHOTS.md) · [Architecture](docs/architecture.md) · [Updates](docs/UPDATE-PROTOCOL.md) · [Artwork licenses](assets/visual-assets/SOURCES.md) · [Report an issue](https://github.com/ivan22822/QemuM/issues/new/choose)

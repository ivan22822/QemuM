<div align="center">

# QemuM

**QEMU manager for Windows 10 and 11 x64**

Run individual virtual machines or complete multi-VM labs, manage their networks, and return to saved states.

[Download installer](https://github.com/ivan22822/QemuM/releases/download/v0.1.0-alpha.7/QemuM-0.1.0-alpha.7-Setup.exe) · [Releases](https://github.com/ivan22822/QemuM/releases/tag/v0.1.0-alpha.7) · [User guide in Russian](docs/ALPHA-GUIDE.md) · [Русский](README.ru.md)

</div>

![A lab with three virtual machines in QemuM](docs/screenshots/workspace.png)

[Running machines and networking](docs/DASH-NET.md) · [NIC hotplug](docs/NIC-HOTPLUG.md)

## Appearance and live lab connections

Open **Service → Application settings → Appearance** (Сервис → Настройки приложения → Оформление). Preview changes in open windows. Apply saves the choice. Cancel, Esc and the close button restore the last saved theme. System follows the Windows app colour mode. Windows high contrast takes priority. Windows controls native file dialogs, message boxes and parts of the title bar.

Each data directory, including a portable profile, has its own `qemum-theme.txt`. To reset, close the manager and rename this file. A missing or invalid preference starts in Light. This setting stays outside VM configurations, lab definitions and exports.

When reopening a running lab, check the selected network in the overview. Open **Горячая сеть** to reconcile an unconfirmed switch before retrying. A connected port does not verify guest IP connectivity. Check the guest address and renew DHCP if needed. A temporary NIC lasts until shutdown.

## Features

| Area | What you can do |
| --- | --- |
| **Virtual machines** | Configure CPU, memory, disks, ISO images, extra media/drivers, and QEMU arguments. Start, pause, and shut down VMs through QMP. |
| **Disks and Windows drivers** | Open **Диски и драйверы…** in VM creation or settings to attach extra ISO images, floppy images (`.img`/`.flp`), extra virtual disks (RO/RW, VirtIO/SATA/IDE), or driver folders (auto-packaged into a read-only ISO9660/Joliet image). Save a reusable `virtio-win.iso` path in application settings and optionally enable minimal `autounattend.xml` VirtIO driver preloading. |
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

Starting a VM or lab switches the manager to its dashboard before QEMU opens. Use **← Менеджер** to return without stopping guests. Pin and reorder tabs for the session, switch with Ctrl+Tab or Ctrl+Shift+Tab and hide with Ctrl+W. **Открыть дашборд** restores hidden guests.

The dashboard distinguishes DHCP leases from recent Guest Agent observations. Neither proves reachability. SSH and RDP use the Windows clients. CPU time, process I/O and switch port frame totals are cumulative. ISO shows the primary image selected at launch. Change it in settings for the next start. Unavailable data is marked **н/д**.

The screenshots show the Russian-language interface.

| VM settings | Snapshots |
| --- | --- |
| ![CPU, memory, display, and launch profile](docs/screenshots/machine-settings.png) | ![Snapshot list and disk snapshot details](docs/screenshots/snapshots.png) |

![Lab network topology and connection status](docs/screenshots/stand-network.png)

## Windows 10 / 11 installation tips (WHPX)

- **Recommended path:** Keep the disk controller on **VirtIO** with the standard **WHPX** profile and `std` video, attach `virtio-win.iso` via **Диски и драйверы… → Драйверы Windows (virtio-win)…**, and load `viostor\w11\amd64` (or `viostor\w10\amd64`) in Windows Setup — or enable the opt-in **Автоподготовка драйверов Windows (`autounattend.xml`)** checkbox (not recommended for custom ISOs that ship their own `autounattend.xml`).
- **SATA (Windows) under WHPX:** Standard `WHPX` (`kernel-irqchip=on`) can hang on Windows 11 with AHCI/SATA or USB xHCI. Select **WHPX · Windows (`kernel-irqchip=off`)** (without KVM-only `hv_*` flags, which hang Windows under WHPX) and use `std` video during Windows Setup (switch to `virtio` after installing `virtio-win-guest-tools`).
- **Guest reboots under WHPX:** QemuM intercepts guest resets under WHPX (`-no-reboot` + dedicated QMP event monitor) and performs a clean restart from the virtual disk (`order=c`) with loop protection, without affecting normal guest shutdowns.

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

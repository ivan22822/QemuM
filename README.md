<div align="center">

# QemuM

**QEMU manager for Windows 10 and 11 x64**

Start a single VM or a whole lab. Switch between running guests, manage their network connections and restore disk snapshots from one Windows application.

[Download installer](https://github.com/ivan22822/QemuM/releases/download/v0.2.1/QemuM-0.2.1-Setup.exe) · [Releases](https://github.com/ivan22822/QemuM/releases/tag/v0.2.1) · [User guide in Russian](docs/ALPHA-GUIDE.md) · [Русский](README.ru.md)

</div>

![QemuM in dark mode with Ubuntu Desktop running](docs/screenshots/workspace.png)

*The interface is in Russian. Screenshots use demo machines in dark mode.*

## Quick start

Install 0.1.0-alpha.8 first if you use the legacy updater. Reopen Updates after installation to check for the next release.

1. Download and run the [Windows x64 installer](https://github.com/ivan22822/QemuM/releases/download/v0.2.1/QemuM-0.2.1-Setup.exe). Setup uses a detected QEMU installation or offers to install it.
2. Create a VM and select a disk or ISO. For WHPX hardware acceleration, enable firmware virtualization and the Windows Hypervisor Platform feature. Software acceleration through TCG is also available.
3. For a lab, switch to lab mode, add VMs, and open the network editor. Configure addresses in the guests and verify connectivity from within their operating systems.

Use **↑ / ↓** to select a VM or lab, **Enter** to start it, and **Esc** to close a dialog. Choose **Сервис → Обновления** to open the updater after confirming that the manager can close. If the manager fails to start, use the QemuM recovery shortcut in the Start menu. [Installation and recovery guide in Russian](docs/ALPHA-GUIDE.md)

Use the arrow to the left of a lab name to show its machines. The overview shows the machine or lab state in a single large label.

The **…** menu on a VM offers ZIP restore, ZIP export, diagnostics and deletion. Open **Параметры** at the top right for configuration and additional VM actions. On a lab, use **…** to edit the name or members, duplicate the lab, export a report or remove the folder. Open **Параметры → Сеть и соединения** to edit the lab network. Use the dashboard to add adapters, switch networks, restart a running VM or force it to stop. The circled **i** beside the tabs opens lab help.

## Running machines

Starting a VM or lab switches the manager to its dashboard before QEMU opens. Use **← Менеджер** to return without stopping guests. Pin and reorder tabs for the session, switch with Ctrl+Tab or Ctrl+Shift+Tab and hide with Ctrl+W. **Открыть дашборд** restores hidden guests.

![Three VM tabs and the selected network adapter](docs/screenshots/dashboard.png)

The dashboard distinguishes DHCP leases from recent Guest Agent observations. Neither proves reachability. SSH and RDP use the Windows clients. CPU time, process I/O and switch port frame totals are cumulative. ISO shows the primary image selected at launch. Change it in settings for the next start. Unavailable data is marked **н/д**.

## Lab networking

Open **Сеть и соединения** to connect adapters to a local switch. The diagram shows QEMU connections. Verify IP connectivity inside the guests.

![Ubuntu, Debian and Alpine on the same LAN](docs/screenshots/stand-network.png)

After a full power-off, start a VM separately or in a stand. QemuM prepares eight slots including boot NICs by default for TCG, WHPX and automatic profiles. Use the dashboard to add, remove, restore or replace VirtIO, e1000e, e1000 and rtl8139 cards. Network changes may interrupt SSH or RDP. Check guest drivers and IP addresses. WHPX hotplug was tested with QEMU 11.1.1 and Alpine virt 3.24.3 (PCI enumeration only for rtl8139).

The dashboard lists machines whose group launch was not confirmed. Resolve an uncertain removal on the affected VM before changing its route or cable.

Use **Обзор** in the running dashboard to select a VM or enable live QEMU window previews. Ctrl+1–9 selects a tab. Drag tabs within their pinned or unpinned group.

[Running machines and networking](docs/DASH-NET.md) · [NIC hotplug](docs/NIC-HOTPLUG.md)

## VM settings and service tools

Open **Параметры** for CPU, RAM, display and disk settings. For ZIP, JSON or VirtualBox migration, use **Сервис → Копии и перенос**.

| VM settings | Service |
| --- | --- |
| ![Virtual hardware](docs/screenshots/machine-settings.png) | ![Service menu](docs/screenshots/service.png) |

QemuM follows the Windows app theme by default. Choose **Сервис → Настройки приложения → Тема приложения** to preview Light, Dark or System. Click **Применить** to save. Esc restores the previous theme.

## Features

| Area | What you can do |
| --- | --- |
| **Virtual machines** | Configure CPU, memory, disks, ISO images, extra media/drivers, and QEMU arguments. Start, pause, and shut down VMs through QMP. |
| **Disks and Windows drivers** | Open **Диски и драйверы…** in VM creation or settings to attach extra ISO images, floppy images (`.img`/`.flp`), extra virtual disks (RO/RW, VirtIO/SATA/IDE), or driver folders (auto-packaged into a read-only ISO9660/Joliet image). Save a reusable `virtio-win.iso` path in application settings and optionally enable minimal `autounattend.xml` VirtIO driver preloading. |
| **Labs** | Group VMs into a lab, define boot order and delays, and inspect the execution plan and operation log. |
| **Networking** | Connect adapters through a local L2 switch, TCP links, or multicast. The topology shows lab members and QEMU connection status. |
| **[VirtualBox migration](docs/VIRTUALBOX-MOVE.md)** | Preview a powered-off machine, standalone VDI or supported OVF/OVA export and create independent QCOW2 disks. |
| **Snapshots** | Restore a disk snapshot or save the full machine state with RAM on supported TCG profiles. |
| **VM transfer** | Export a ZIP with independent disk copies. JSON transfers settings and references to existing disks and ISO images. |

## Windows 10 / 11 installation tips (WHPX)

- **Recommended path:** Keep the disk controller on **VirtIO** with the standard **WHPX** profile and `std` video, attach `virtio-win.iso` via **Диски и драйверы… → Драйверы Windows (virtio-win)…**, and load `viostor\w11\amd64` (or `viostor\w10\amd64`) in Windows Setup — or enable the opt-in **Автоподготовка драйверов Windows (`autounattend.xml`)** checkbox (not recommended for custom ISOs that ship their own `autounattend.xml`).
- **SATA (Windows) under WHPX:** Standard `WHPX` (`kernel-irqchip=on`) can hang on Windows 11 with AHCI/SATA or USB xHCI. Select **WHPX · Windows (`kernel-irqchip=off`)** (without KVM-only `hv_*` flags, which hang Windows under WHPX) and use `std` video during Windows Setup (switch to `virtio` after installing `virtio-win-guest-tools`).
- **Guest reboots under WHPX:** QemuM intercepts guest resets under WHPX (`-no-reboot` + dedicated QMP event monitor) and performs a clean restart from the virtual disk (`order=c`) with loop protection, without affecting normal guest shutdowns.

## Alpha limitations

- Live switching supports plain and Access switch ports. Trunk ports are unavailable as targets.
- RAM snapshots are disabled for the tested WHPX configuration. The alpha installer is distributed without a publisher signature. [Snapshot limits in Russian](docs/SNAPSHOTS.md)

## Build and documentation

Local builds require Windows, .NET Framework 4.x with `csc.exe`, and Python 3.12+. QEMU is required to run VMs and integration checks.

```powershell
python tools/build.py
.\build\app\VMManager.exe
```

`src/gui/` contains the WinForms interface, `src/backend/` the Python and QMP service, `src/switch/` the local switch, and `src/launcher/` setup and updates. Run `python tools/test.py` for unit tests, add `--gui` for interface tests, or use `--qemu` for integration checks with disposable TCG guests.

[Labs](docs/STANDS.md) · [Virtual L2 switch](docs/L2-SWITCH.md) · [Snapshots](docs/SNAPSHOTS.md) · [Architecture](docs/architecture.md) · [Updates](docs/UPDATE-PROTOCOL.md) · [Artwork licenses](assets/visual-assets/SOURCES.md) · [Report an issue](https://github.com/ivan22822/QemuM/issues/new/choose)

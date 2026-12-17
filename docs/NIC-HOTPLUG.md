# Temporary network adapters in QemuM

> This document covers the legacy slot workflow. See [dashboard networking](DASH-NET.md) for NET-06.

See [the dashboard guide](DASH-NET.md) for automatic preparation and saved cards. The instructions below describe the older explicit single-slot plan.

[Русский и технические подробности](NIC-HOTPLUG.ru.md)

This experimental feature adds a second VirtIO adapter for the current stand session. The Windows test configuration uses QEMU 11.1.1, q35, TCG and Alpine Linux. Other guest systems, standalone VMs and other accelerators have not been qualified.

1. Stop the stand. Set the VM launch profile to TCG and assign a MAC to its primary VirtIO adapter. Choose a separate plain switch with a free port and no existing connection to this VM. NAT, VLANs, trunks, custom PCIe topology in Extra args and simultaneous preparation for live network switching are unsupported.
2. Open **Stands → Temporary adapter** (Стенды → Временная карта) or **Adapters → Temporary adapter** in the stand network editor. Save pending edits first. Select the VM and switch, choose **Create plan** (Создать план), review it and confirm launch. QemuM prepares one PCIe slot, rp1, for this boot.
3. Reopen **Temporary adapter** while the VM is running. Check the switch and MAC before choosing **Attach** (Подключить карту). Match the MAC with `ip link` and check `ip -br addr` on Linux. Use the guest network manager to request a DHCP lease or assign an unused static address. Test a peer on the new network. QEMU can confirm the device is present even when guest connectivity is unknown.
4. Before choosing **Remove** (Удалить карту), verify the MAC and ensure you have console access or a second management path. Sessions and forwarding through the device will break. Its DHCP lease may remain until expiry. Switching a network or disconnecting a cable retains the device. Edit VM settings for permanent changes on the next boot.

Esc closes the dialog. A submitted operation continues. If the reply is lost, reopen the dialog and choose **Reconcile and clean up** (Сверить и очистить). A removed device can still have a port awaiting cleanup. Wait for confirmation before reusing the port. If ownership is uncertain, collect stand diagnostics and VM events. Leave ports and runtime files intact. The temporary device is absent on a cold boot.

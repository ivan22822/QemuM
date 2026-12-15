# Перенос VirtualBox → QemuM / VirtualBox migration

## Русский

1. Создай резервную копию. Штатно выключи гостя, закрой окно ВМ. Не запускай оригинал во время переноса. В «Сервис» открой «Перенести из VirtualBox». Укажи доверенный .vbox, самостоятельный .vdi или экспорт .ovf/.ova, имя и новую папку на локальном диске.
2. Для снимков выбирай зарегистрированную .vbox с доступным VBoxManage. Нужна вся цепочка активного диска. Если VBoxManage недоступен, в VirtualBox создай полную копию только текущего состояния выключенной машины, затем выбери её независимый VDI. Нельзя брать базовый диск вместо дочернего.
3. Проверь предпросмотр. Для одиночного VDI выбери прошивку и контроллер вручную. Для EFI нужна доверенная единая прошивка OVMF x64 (.fd), совместимая с QEMU -bios. Файл необходим и после импорта. NVRAM VirtualBox не переносится. Может понадобиться резервный EFI-загрузчик. Secure Boot и TPM не воспроизводятся.
4. Для Windows заранее проверь в исходной системе режим BIOS через msinfo32 и наличие загрузочного драйвера SATA AHCI или IDE. Флажок фиксирует твоё подтверждение. Программа не исследует реестр гостя. Если драйвер не подтверждён, отложи перенос. Возможна повторная активация. Для LUKS вводи пароль только в госте.
5. Выбери один NAT с новым MAC либо отключение сети. Проверь статический IP, имя интерфейса и DHCP после старта. Канал QGA необязателен. Установка гостевого агента выполняется внутри копии. Он не устанавливается автоматически.
6. Нажми «Перенести». Отмена во время копирования VBoxManage ждёт окончания этого шага. После проверки явно подтверди запуск. Прочитай контрольные файлы, проверь оба диска, сеть, повторный вход. Только после проверки и отдельного согласия удаляй Guest Additions штатным деинсталлятором внутри копии. Менеджер не удаляет гостевые программы.

Ограничения для .vbox и .vdi — x86, один или два отдельных VDI 1.1 на одном SATA AHCI или IDE контроллере. Для IDE используется PC, для SATA — Q35. Модель чипсета может отличаться. Нет переноса RAM, дерева снимков, сетевых правил, общего слоя двух дисков, шифрования контейнера VirtualBox. Загрузка полноценной ОС и совместимость с VBoxManage требуют проверки.

### Экспорт VirtualBox

Выбери .ovf рядом с дисками и одноимённым .mf, если он есть, или несжатый .ova (обычный TAR). Поддержан один компьютер x86 в OVF 1.x с расширением vbox:Machine, одним или двумя автономными дисками streamOptimized VMDK и UUID, совпадающими с подключениями IDE или AHCI. Нужны простые имена файлов без каталогов, URL и кодирования процентов. ISO, подписи, составные диски и другие гипервизоры не поддерживаются.

Предпросмотр проверяет структуру и хеш OVF. Манифест SHA-1, SHA-256 или SHA-512 должен охватывать дескриптор и каждый диск. Хеши дисков сверяются при копировании. Без манифеста остаётся сравнение QCOW2 с VMDK. Используй только доверенные экспорты. Проверено на тестовых дескрипторах и VMDK от QEMU. Совместимость с экспортом установленного VirtualBox пока не подтверждена.

## English

Shut the guest down cleanly and keep the original offline. Open Service → «Перенести из VirtualBox». Choose a trusted .vbox, standalone VDI or .ovf/.ova export, a new machine name and an unused local folder. Snapshot chains require the registered machine, VBoxManage and all parents. Otherwise make a full clone of the current powered-off state in VirtualBox. Never substitute a base disk for the active child.

Review the firmware, storage driver and disk order. Standalone images need manual firmware and bus selection. EFI requires a trusted combined x64 OVMF .fd for QEMU -bios. Keep the firmware file available. There is no persistent EFI variable store. A fallback EFI loader may be required. Confirm Windows boot driver readiness manually and expect possible reactivation. Unlock LUKS only inside the guest.

Select one NAT adapter with a fresh MAC or disconnected networking. Static addressing may require changes. QGA is optional and requires a separately installed guest agent. Cancellation waits for a running VBoxManage clone. Boot explicitly, verify the markers, network and a second login. Only with separate approval, uninstall Guest Additions inside the imported copy after verification.

VDI scope — x86, one or two VDI 1.1 images on a single SATA AHCI or IDE controller, mapped to Q35 or PC respectively. No memory state, snapshot history, shared parents, Secure Boot, TPM, encrypted VirtualBox containers, or original network rules. Real OS and VBoxManage checks remain pending.

### VirtualBox exports

Choose a standalone .ovf next to its disks and optional matching .mf, or a plain uncompressed .ova TAR. Only one x86 OVF 1.x system with a vbox:Machine extension and one or two standalone streamOptimized VMDKs is accepted. Disk UUIDs must match the IDE or AHCI attachments. Use simple flat names without directories, URLs or percent escapes. No ISO, signature files, split disks or other hypervisors.

Preview checks the descriptor and its digest. An optional SHA-1, SHA-256 or SHA-512 manifest must cover the descriptor and every disk. Disk digests are verified while staging. Without a manifest the importer still compares each QCOW2 against its VMDK. Use trusted exports only. Synthetic descriptors and QEMU-produced VMDKs were tested. Native VirtualBox exports remain unverified.

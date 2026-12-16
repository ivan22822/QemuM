using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed class ExtraDiskOptionsDialog : MotionDialog {
    readonly FieldInput pathInput;
    readonly ThemedSelector kindCombo;
    readonly ChoiceStrip kindChoices;
    readonly ThemedSelector busCombo;
    readonly ChoiceStrip busChoices;
    readonly CheckBox readOnlyCheck;
    readonly Control busRow;
    public Dictionary<string, object> MediaItem { get; private set; }

    public ExtraDiskOptionsDialog() {
        Text = "Дополнительный диск или дискета";
        Theme.Form(this, 700, 470);
        pathInput = Theme.Input();
        pathInput.Placeholder = "Выбери файл диска (.qcow2, .vdi, .raw, .vhdx) или дискеты (.img, .flp)";
        kindCombo = Theme.Combo("Доп. виртуальный диск", "Образ дискеты (.img / .flp)");
        kindChoices = new ChoiceStrip(2, "Доп. виртуальный диск", "Образ дискеты (.img / .flp)");
        kindChoices.Bind(kindCombo);
        busCombo = Theme.Combo("virtio", "sata", "ide");
        busCombo.SelectedIndex = 0;
        busChoices = new ChoiceStrip(3, "VirtIO", "SATA", "IDE");
        busChoices.Bind(busCombo);
        readOnlyCheck = new CheckBox { ForeColor = Theme.Text,
            Text = "Только чтение (безопасно для одновременного подключения к нескольким ВМ)",
            AutoSize = true,
            BackColor = Color.Transparent,
            Checked = false
        };

        var fields = Theme.Fields();
        Theme.Row(fields, "Тип носителя", kindChoices, true);
        Theme.Row(fields, "Файл образа", Theme.Browse(pathInput, false, "Диски и дискеты|*.qcow2;*.qcow;*.vdi;*.raw;*.vhdx;*.vmdk;*.vhd;*.img;*.flp|Все файлы|*.*"), true);
        busRow = Theme.Row(fields, "Шина диска", busChoices, true);
        Theme.Row(fields, "Режим доступа", readOnlyCheck, true);
        Theme.Row(fields, "", Theme.Label("Для read-write диска сохраняется строгий контроль владения: две ВМ не могут одновременно писать в один файл.", 9, Theme.Muted), true);

        kindCombo.SelectedIndexChanged += (s, e) => {
            bool isFloppy = kindCombo.SelectedIndex == 1;
            busRow.Visible = !isFloppy;
            if (isFloppy) readOnlyCheck.Checked = true;
        };
        pathInput.TextChanged += (s, e) => {
            string ext = "";
            try { ext = Path.GetExtension(pathInput.Text.Trim()).ToLowerInvariant(); } catch (ArgumentException) { }
            if (ext == ".flp") {
                kindCombo.SelectedIndex = 1;
                readOnlyCheck.Checked = true;
            }
        };

        var buttons = Theme.Flow();
        buttons.Controls.Add(Theme.Button("Добавить", Accept, true));
        buttons.Controls.Add(Theme.Button("Отмена", () => { DialogResult = DialogResult.Cancel; Close(); }));
        Theme.AuxiliaryDialog(this, new ScrollSurface(fields), buttons, "Дополнительный диск или дискета", "Подключение образа диска или дискеты к ВМ.");
    }

    void Accept() {
        string path = pathInput.Text.Trim();
        if (String.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) {
            MessageBox.Show(this, "Укажи полный путь к существующему файлу диска или дискеты.", "Дополнительный носитель", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (!File.Exists(path)) {
            MessageBox.Show(this, "Файл не найден: " + path, "Дополнительный носитель", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        bool isFloppy = kindCombo.SelectedIndex == 1;
        var item = J.O(
            "kind", isFloppy ? "floppy" : "disk",
            "path", path,
            "readonly", readOnlyCheck.Checked,
            "bus", isFloppy ? "floppy" : Convert.ToString(busCombo.SelectedItem)
        );
        MediaItem = item;
        DialogResult = DialogResult.OK;
        Close();
    }
}

sealed class MediaTable : ThemedList {
    internal const int LogicalHeight = 182;
    // This fixed-height table can receive more than one ScaleControl pass per resize.
    protected override float RowScale { get { return Math.Max(1f, Height / (float)LogicalHeight); } }
    internal sealed class Entry {
        internal string[] Cells;
        internal string Path;
        public override string ToString() { return String.Join(" · ", Cells) + "  (" + Path + ")"; }
    }
    protected override int HeaderHeight { get { return (int)Math.Round(32 * RowScale); } }
    protected override string RowHint(int index) { return Items[index].ToString(); }

    void DrawCells(Graphics g, Rectangle row, string[] cells, bool header, bool selected) {
        int pad = (int)(12 * RowScale);
        int[] stops = { 0, 34, 52, 66, 85, 100 };
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
            TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping;
        using (var font = UiTypography.Gdi((header ? 10 : 11) * RowScale, header ? 500 : 400)) {
            for (int i = 0; i < cells.Length; i++) {
                int left = row.Width * stops[i] / 100;
                int right = row.Width * stops[i + 1] / 100;
                var area = new Rectangle(left + pad, row.Top, Math.Max(1, right - left - pad), row.Height);
                var ink = header ? Theme.Muted : selected ? Theme.OnSelected : Theme.Text;
                if (!header && i == 4) ink = cells[i] == "Найден" ? Theme.Green : Theme.Red;
                TextRenderer.DrawText(g, cells[i], font, area, ink, flags);
            }
        }
    }
    protected override void DrawHeader(Graphics g) {
        var row = new Rectangle(0, 0, ContentWidth, HeaderHeight);
        DrawCells(g, row, new[]{"Носитель", "Тип", "Шина", "Доступ", "Файл"}, true, false);
        using (var pen = new Pen(Theme.Line)) g.DrawLine(pen, 0, HeaderHeight-1, ContentWidth, HeaderHeight-1);
        if (Items.Count == 0 && Height > HeaderHeight)
            TextRenderer.DrawText(g, "Добавьте ISO, диск или папку с драйверами", Font,
                new Rectangle(0, HeaderHeight, ContentWidth, Height - HeaderHeight), Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
    protected override void DrawItem(Graphics g, int index, Rectangle bounds, bool active) {
        DrawSelection(g, index, bounds, active);
        DrawCells(g, bounds, ((Entry)Items[index]).Cells, false, active);
    }
}

sealed class DisksAndDriversDialog : MotionDialog {
    readonly Backend backend;
    readonly Dictionary<string, object> vmContext;
    readonly List<Dictionary<string, object>> items = new List<Dictionary<string, object>>();
    internal readonly ThemedList MediaList = new MediaTable();
    internal readonly CheckBox AutounattendCheck;
    internal readonly Label WarningLabel;
    internal readonly Label VirtioStatusLabel;
    internal readonly Button AddIsoButton, AddDiskButton, AddFolderButton, VirtioButton, RemoveButton, ApplyButton, CloseCancelButton;
    string cachedVirtioPath = "";
    string virtioDownloadUrl = "https://fedorapeople.org/groups/virt/virtio-win/direct-downloads/stable-virtio/virtio-win.iso";
    readonly CancellationTokenSource cts = new CancellationTokenSource();

    public object[] ResultMedia { get; private set; }
    public bool ResultAutounattend { get; private set; }

    static bool IsReadOnly(object raw, string kind) {
        if (kind == "iso" || kind == "folder") return true;
        object val = J.V(raw, "readonly");
        return val is bool ? (bool)val : (kind == "floppy");
    }

    public static string SummaryText(IEnumerable<object> mediaList, bool autounattend) {
        var list = (mediaList ?? new object[0]).OfType<object>().ToList();
        if (list.Count == 0 && !autounattend) return "Доп. носители: нет";
        var names = new List<string>();
        foreach (object raw in list) {
            string kind = J.S(raw, "kind", "disk");
            string path = J.S(raw, "path", "");
            string shortName = String.IsNullOrEmpty(path) ? kind : Path.GetFileName(path.TrimEnd('\\', '/'));
            if (String.IsNullOrEmpty(shortName)) shortName = path;
            bool ro = IsReadOnly(raw, kind);
            string kindLabel = kind == "iso" ? "CD" : kind == "floppy" ? "Дискета" : kind == "folder" ? "Папка" : J.S(raw, "bus", "virtio").ToUpperInvariant();
            names.Add(shortName + " (" + kindLabel + ", " + (ro ? "только чтение" : "чтение/запись") + ")");
        }
        if (autounattend) names.Add("autounattend.xml (RO)");
        string joined = String.Join(", ", names.Take(2));
        if (names.Count > 2) joined += " и ещё " + (names.Count - 2);
        return "Доп. носители: " + list.Count + " · " + joined;
    }

    public static string CompatibilityHint(string diskBus, string profileId, string vga) {
        if (diskBus == "sata" && (profileId == "whpx" || profileId == "auto" || profileId == "whpx-cpu-limited" || profileId == "whpx-qemu64")) {
            return "Совет: для Windows на SATA под WHPX выбери контроллер VirtIO + virtio-win.iso (со стандартным WHPX) или профиль «WHPX · Windows (kernel-irqchip=off)».";
        }
        if (vga == "virtio" && diskBus == "sata") {
            return "Совет: на этапе установки Windows (WinPE) рекомендуется видеоадаптер std; переключите на virtio после установки драйверов.";
        }
        return "";
    }

    public DisksAndDriversDialog(Backend backend, Dictionary<string, object> vmContext, IEnumerable<object> currentMedia, bool autounattend) {
        this.backend = backend;
        this.vmContext = new Dictionary<string, object>(vmContext ?? new Dictionary<string, object>());
        if (currentMedia != null) {
            foreach (object raw in currentMedia) {
                var d = J.D(raw);
                if (d.Count > 0) items.Add(new Dictionary<string, object>(d));
            }
        }

        Text = "Диски и драйверы";
        Theme.Form(this, 940, 760);
        Disposed += (s, e) => { try { cts.Cancel(); cts.Dispose(); } catch (ObjectDisposedException) { } };

        var body = Theme.Flow(true);
        body.Dock = DockStyle.Top;
        body.Padding = new Padding(0);

        MediaList.BackColor = Theme.Panel;
        MediaList.AccessibleName = "Дополнительные носители";
        MediaList.Height = MediaTable.LogicalHeight;
        MediaList.ItemHeight = 36;
        MediaList.Dock = DockStyle.None;
        MediaList.Margin = new Padding(0, 0, 0, 12);

        var actionRow = Theme.Flow();
        actionRow.Dock = DockStyle.None;
        actionRow.Margin = new Padding(0, 0, 0, 10);
        AddIsoButton = Theme.Button("Добавить ISO…", () => Safe(AddIso));
        AddDiskButton = Theme.Button("Диск или дискета…", () => Safe(AddDiskOrFloppy));
        AddFolderButton = Theme.Button("Папка драйверов…", () => Safe(AddFolder));
        VirtioButton = Theme.Button("Подключить virtio-win.iso…", () => Safe(AttachVirtioWin));
        RemoveButton = Theme.Button("Убрать из списка", () => Safe(RemoveSelected), false, true);
        actionRow.Controls.Add(AddIsoButton);
        actionRow.Controls.Add(AddDiskButton);
        actionRow.Controls.Add(AddFolderButton);
        ((PolarButton)AddIsoButton).IconName = "plus";
        ((PolarButton)AddFolderButton).IconName = "dialog:folder";
        actionRow.Controls.Add(RemoveButton);

        foreach (Control button in actionRow.Controls) button.Margin = new Padding(0, 0, 10, 8);
        var drivers = Theme.Flow();
        drivers.Dock = DockStyle.None;
        VirtioButton.Margin = new Padding(0, 0, 16, 10);
        VirtioStatusLabel = Theme.Label(backend == null ? "Образ не выбран" : "Проверка сохранённого образа…", 10, Theme.Muted);
        VirtioStatusLabel.Margin = new Padding(0, 10, 0, 10);
        drivers.Controls.Add(VirtioButton);
        drivers.Controls.Add(VirtioStatusLabel);

        AutounattendCheck = new CheckBox { ForeColor = Theme.Text,
            Text = "Автоподготовка драйверов Windows (autounattend.xml)",
            AutoSize = true,
            BackColor = Color.Transparent,
            Checked = autounattend,
            Margin = new Padding(0, 4, 0, 4)
        };
        var autoHint = Theme.Label(
            "Установщик получит пути к viostor для Windows 10 и 11 x64. При первом входе запустится тихая установка virtio-win-guest-tools.exe. " +
            "Язык, разделы и учётная запись не изменятся. Если в ISO уже есть autounattend.xml, отключите эту опцию.", 10, Theme.Muted);
        var manualHint = Theme.Label(
            "В установщике Windows выберите «Загрузить драйвер» и укажите viostor\\w11\\amd64 или viostor\\w10\\amd64 на ISO. " +
            "После установки запустите virtio-win-guest-tools.exe с этого же диска.", 10, Theme.Muted);
        foreach (var hint in new[]{autoHint, manualHint}) hint.Margin = new Padding(21, 4, 0, 10);
        Action instructions = () => {
            autoHint.Visible = AutounattendCheck.Checked;
            manualHint.Visible = !AutounattendCheck.Checked;
        };
        AutounattendCheck.CheckedChanged += (s, e) => { instructions(); UpdateState(); };
        instructions();
        WarningLabel = Theme.Label("", 10, Theme.Yellow);
        WarningLabel.Margin = new Padding(0, 2, 0, 0);

        var mediaTitle = Theme.Label("Дополнительные носители", 13, null, true);
        var driversTitle = Theme.Label("Драйверы Windows", 13, null, true);
        mediaTitle.Margin = driversTitle.Margin = new Padding(0, 0, 0, 12);
        body.Controls.AddRange(new Control[]{mediaTitle, MediaList, actionRow, driversTitle, drivers,
            AutounattendCheck, autoHint, manualHint, WarningLabel});
        Action fit = () => {
            int w = Math.Max(300, body.ClientSize.Width);
            if (MediaList.Width != w) MediaList.Width = w;
            foreach (var block in new Control[]{actionRow, drivers, AutounattendCheck, autoHint, manualHint, WarningLabel})
                block.MaximumSize = new Size(w - block.Margin.Horizontal, 0);
            int available = w - VirtioButton.PreferredSize.Width - VirtioButton.Margin.Horizontal - 4;
            VirtioStatusLabel.MaximumSize = new Size(available > 200 ? available : w, 0);
        };
        body.SizeChanged += (s, e) => fit();

        var buttons = Theme.Flow();
        ApplyButton = Theme.Button("Применить", () => Safe(ApplyChanges), true);
        CloseCancelButton = Theme.Button("Отмена", CancelChanges);
        buttons.Controls.Add(ApplyButton);
        buttons.Controls.Add(CloseCancelButton);

        Theme.AuxiliaryDialog(this, new ScrollSurface(body), buttons, "Диски и драйверы",
            "Подключите носители для следующего запуска виртуальной машины.");
        mediaTitle.Font = UiTypography.Make(13, 600);
        driversTitle.Font = UiTypography.Make(13, 600);
        Shown += (s, e) => fit();

        MediaList.SelectedIndexChanged += (s, e) => RemoveButton.Enabled = MediaList.SelectedIndex >= 0;
        RenderList();
        UpdateState();
        LoadVirtioSettingAsync();
    }

    void Safe(Action action) {
        try { action(); }
        catch (Exception error) { MessageBox.Show(this, error.Message, "Диски и драйверы", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    void LoadVirtioSettingAsync() {
        if (backend == null) return;
        var sync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(sync);
        var token = cts.Token;
        Action load = async () => {
            if (IsDisposed || token.IsCancellationRequested) return;
            try {
                Program.EnsureUiContext();
                object res = await Task.Run(() => Backend.WithReadCancellation(() => backend.Call("media_settings_get", J.O()), token));
                if (IsDisposed || token.IsCancellationRequested) return;
                cachedVirtioPath = J.S(res, "virtio_win_iso", "");
                string url = J.S(res, "download_url", "");
                if (!String.IsNullOrEmpty(url)) virtioDownloadUrl = url;
                UpdateVirtioLabel();
            } catch (Exception) {
                if (!IsDisposed && !token.IsCancellationRequested)
                    VirtioStatusLabel.Text = "Не удалось прочитать путь к образу. Выберите ISO вручную.";
            }
        };
        if (Presentation != null) Presentation.Presented += load;
        else Shown += (s, e) => load();
    }

    void UpdateVirtioLabel() {
        if (String.IsNullOrEmpty(cachedVirtioPath)) {
            VirtioStatusLabel.Text = "Образ не выбран. Выберите файл или откройте страницу загрузки.";
        } else {
            bool exists = File.Exists(cachedVirtioPath);
            bool attached = items.Any(m => String.Equals(J.S(m, "path"), cachedVirtioPath, StringComparison.OrdinalIgnoreCase));
            VirtioStatusLabel.Text = (!exists ? "Файл не найден" : attached ? "Подключён" : "Сохранённый образ") + "   ·   " + cachedVirtioPath;
        }
    }

    internal void AddMediaItem(Dictionary<string, object> item) {
        string newPath = J.S(item, "path", "").Trim();
        if (items.Any(existing => String.Equals(J.S(existing, "path", "").Trim(), newPath, StringComparison.OrdinalIgnoreCase))) {
            throw new InvalidOperationException("Этот носитель уже добавлен в список: " + newPath);
        }
        items.Add(new Dictionary<string, object>(item));
        RenderList();
        UpdateState();
    }

    void AddIso() {
        using (var picker = new OpenFileDialog { Title = "Выбери дополнительный ISO-образ", Filter = "Образы ISO|*.iso|Все файлы|*.*" }) {
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            AddMediaItem(J.O("kind", "iso", "path", picker.FileName, "readonly", true, "bus", "auto"));
        }
    }

    void AddDiskOrFloppy() {
        using (var dlg = new ExtraDiskOptionsDialog()) {
            if (dlg.ShowDialog(this) != DialogResult.OK || dlg.MediaItem == null) return;
            AddMediaItem(dlg.MediaItem);
        }
    }

    void AddFolder() {
        using (var picker = new FolderBrowserDialog { Description = "Выбери папку с распакованными драйверами (будет автоматически собрана в read-only ISO при запуске)", ShowNewFolderButton = false }) {
            if (picker.ShowDialog(this) != DialogResult.OK || String.IsNullOrWhiteSpace(picker.SelectedPath)) return;
            AddMediaItem(J.O("kind", "folder", "path", picker.SelectedPath, "readonly", true, "bus", "auto"));
        }
    }

    void AttachVirtioWin() {
        if (!String.IsNullOrEmpty(cachedVirtioPath) && File.Exists(cachedVirtioPath)) {
            bool already = items.Any(m => String.Equals(J.S(m, "path", ""), cachedVirtioPath, StringComparison.OrdinalIgnoreCase));
            if (!already) {
                AddMediaItem(J.O("kind", "iso", "path", cachedVirtioPath, "readonly", true, "bus", "auto"));
                return;
            }
            var change = MessageBox.Show(this, "Образ virtio-win.iso уже подключён к этой ВМ.\r\nВыбрать другой файл virtio-win.iso?", "Драйверы Windows (virtio-win)", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (change != DialogResult.Yes) return;
        } else {
            var answer = MessageBox.Show(
                this,
                "Локальный файл virtio-win.iso ещё не выбран.\r\n\r\n" +
                "• Нажми «Да», чтобы указать скачанный файл virtio-win.iso на диске (путь запомнится для всех ВМ).\r\n" +
                "• Нажми «Нет», чтобы открыть официальную ссылку загрузки virtio-win.iso в браузере.",
                "Драйверы Windows (virtio-win)",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Information);
            if (answer == DialogResult.Cancel) return;
            if (answer == DialogResult.No) {
                Process.Start(new ProcessStartInfo(virtioDownloadUrl) { UseShellExecute = true });
                return;
            }
        }
        using (var picker = new OpenFileDialog { Title = "Выбери virtio-win.iso", Filter = "Образ virtio-win (*.iso)|*.iso|Все файлы|*.*" }) {
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            cachedVirtioPath = picker.FileName;
            if (backend != null) {
                backend.Call("media_settings_set", J.O("virtio_win_iso", cachedVirtioPath));
            }
            UpdateVirtioLabel();
            if (!items.Any(m => String.Equals(J.S(m, "path", ""), cachedVirtioPath, StringComparison.OrdinalIgnoreCase))) {
                AddMediaItem(J.O("kind", "iso", "path", cachedVirtioPath, "readonly", true, "bus", "auto"));
            }
        }
    }

    internal void RemoveSelected() {
        int idx = MediaList.SelectedIndex;
        if (idx < 0 || idx >= items.Count) return;
        items.RemoveAt(idx);
        RenderList();
        UpdateState();
    }

    void RenderList() {
        int prev = MediaList.SelectedIndex;
        MediaList.BeginUpdate();
        try {
            MediaList.Items.Clear();
            foreach (var item in items) {
                string kind = J.S(item, "kind", "disk");
                string path = J.S(item, "path", "");
                bool ro = IsReadOnly(item, kind);
                string bus = kind == "iso" || kind == "folder" ? "CD-ROM" : kind == "floppy" ? "Floppy" : J.S(item, "bus", "virtio").ToUpperInvariant();
                string kindText = kind == "iso" ? "ISO" : kind == "floppy" ? "Дискета" : kind == "folder" ? "Папка → ISO" : "Доп. диск";
                bool exists = kind == "folder" ? Directory.Exists(path) : File.Exists(path);
                string status = exists ? "Найден" : "Не найден";
                string shortName = Path.GetFileName(path.TrimEnd('\\', '/'));
                if (String.IsNullOrEmpty(shortName)) shortName = path;
                MediaList.Items.Add(new MediaTable.Entry {
                    Path = path, Cells = new[]{shortName, kindText, bus, ro ? "Чтение" : "Чтение и запись", status}
                });
            }
            if (items.Count > 0) {
                MediaList.SelectedIndex = Math.Max(0, Math.Min(prev < 0 ? 0 : prev, items.Count - 1));
            }
        } finally {
            MediaList.EndUpdate();
        }
        RemoveButton.Enabled = MediaList.SelectedIndex >= 0;
        if (!String.IsNullOrEmpty(cachedVirtioPath)) UpdateVirtioLabel();
    }

    void UpdateState() {
        string diskBus = J.S(vmContext, "disk_bus", "virtio");
        bool hasDriverMedia = items.Any(m => { string k = J.S(m, "kind", ""); return k == "iso" || k == "folder"; });
        bool canAuto = diskBus == "virtio" && hasDriverMedia;
        AutounattendCheck.Enabled = canAuto;
        if (!canAuto && AutounattendCheck.Checked) {
            AutounattendCheck.Checked = false;
        }
        var notes = new List<string>();
        string compat = CompatibilityHint(diskBus, J.S(vmContext, "launch_profile", "whpx"), J.S(vmContext, "vga", "std"));
        if (!String.IsNullOrEmpty(compat)) notes.Add(compat);
        if (!canAuto) {
            notes.Add("Для автоподготовки выберите контроллер VirtIO и подключите virtio-win.iso или папку драйверов.");
        }
        WarningLabel.Visible = notes.Count > 0;
        WarningLabel.Text = String.Join("\r\n", notes);
    }

    internal void ApplyChanges() {
        var candidate = new Dictionary<string, object>(vmContext);
        candidate["extra_media"] = items.Cast<object>().ToArray();
        candidate["windows_autounattend"] = AutounattendCheck.Checked;
        if (backend != null) {
            backend.Call("media_validate", J.O("data", candidate));
        }
        ResultMedia = items.Select(d => (object)new Dictionary<string, object>(d)).ToArray();
        ResultAutounattend = AutounattendCheck.Checked;
        DialogResult = DialogResult.OK;
        Close();
    }

    internal void CancelChanges() {
        DialogResult = DialogResult.Cancel;
        Close();
    }
}

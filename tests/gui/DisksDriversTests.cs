using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

static class DisksDriversTests {
    static void Check(bool value, string message) {
        if (!value) throw new Exception(message);
    }

    static void Capture(Form form, string outputPath) {
        var dlg = (DisksAndDriversDialog)form;
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (!dlg.VirtioStatusLabel.Text.Contains("virtio-win.iso") && wait.ElapsedMilliseconds < 5000) {
            Application.DoEvents();
            System.Threading.Thread.Sleep(10);
        }
        Check(dlg.VirtioStatusLabel.Text.Contains("Подключён"), "saved ISO loaded and attached");
        foreach(float factor in new[]{1f,1.25f,1.2f}) {
            if(factor!=1f)form.Scale(new SizeF(factor,factor));
            CaptureFrame(form, factor==1f?outputPath:outputPath.Replace(".png",factor==1.25f?"-scale125.png":"-scale150.png"));
        }
    }

    static void CaptureFrame(Form form, string outputPath) {
        form.PerformLayout();
        Application.DoEvents();
        var dlg = (DisksAndDriversDialog)form;
        var actions = new[]{dlg.AddIsoButton, dlg.AddDiskButton, dlg.AddFolderButton, dlg.RemoveButton};
        int edge = -8;
        foreach (var button in actions) {
            Check(button.Visible && button.Top == actions[0].Top && button.Left >= edge + 8,
                  "media row gap: " + button.Text);
            Check(button.Parent.ClientRectangle.Contains(button.Bounds), "media action clipped: " + button.Text);
            edge = button.Right;
        }
        Check(!dlg.MediaList.Scrollable, "four rows should fit in the table " + dlg.MediaList.Height + " / " + dlg.MediaList.ItemHeight);
        var list = dlg.MediaList.RectangleToScreen(dlg.MediaList.ClientRectangle);
        var row = actions[0].RectangleToScreen(actions[0].ClientRectangle);
        var driver = dlg.VirtioButton.RectangleToScreen(dlg.VirtioButton.ClientRectangle);
        var apply = dlg.ApplyButton.RectangleToScreen(dlg.ApplyButton.ClientRectangle);
        Check(row.Top >= list.Bottom + 8 && driver.Top >= row.Bottom + 16, "section spacing");
        var surface = dlg.MediaList.Parent.Parent;
        var surfaceRect = surface.RectangleToScreen(surface.ClientRectangle);
        Check(surfaceRect.Bottom <= apply.Top - 12, "footer overlaps content surface");
        if (dlg.MediaList.Parent.Height <= surface.ClientSize.Height) {
            foreach (Control child in dlg.MediaList.Parent.Controls) {
                if (child.Visible) Check(child.RectangleToScreen(child.ClientRectangle).Bottom <= apply.Top - 12,
                                        "footer overlaps content: " + child.Text);
            }
        }
        using (var bmp = new Bitmap(Math.Max(1, form.Width), Math.Max(1, form.Height))) {
            form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
            bmp.Save(outputPath);
        }
    }

    [STAThread]
    static int Main(string[] args) {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Program.TestMode = true;
        string root = args[0];
        string outDir = args[1];
        string python = args.Length > 2 ? args[2] : null;
        try {
            Check(Backend.ReadOnlyCommand("media_settings_get"), "media_settings_get must be ReadOnlyCommand");
            Check(Backend.ReadOnlyCommand("media_validate"), "media_validate must be ReadOnlyCommand");

            string virtioIso = Path.Combine(root, "virtio-win.iso");
            File.WriteAllBytes(virtioIso, new byte[2048]);
            string extraDisk = Path.Combine(root, "extra.qcow2");
            File.WriteAllBytes(extraDisk, new byte[512]);
            string floppyImg = Path.Combine(root, "drv.flp");
            File.WriteAllBytes(floppyImg, new byte[512]);
            string drvDir = Path.Combine(root, "drv-folder");
            Directory.CreateDirectory(drvDir);
            File.WriteAllText(Path.Combine(drvDir, "viostor.inf"), "[Version]\r\n");

            using (var backend = new Backend(root, python)) {
                backend.Open();

                // 1. Verify media_settings_set / media_settings_get persist outside VM configs
                var savedSettings = backend.Call("media_settings_set", J.O("virtio_win_iso", virtioIso));
                Check(J.S(savedSettings, "virtio_win_iso") == virtioIso, "virtio_win_iso saved");
                Check(J.B(savedSettings, "exists"), "virtio_win_iso exists");
                var readSettings = backend.Call("media_settings_get", J.O());
                Check(J.S(readSettings, "virtio_win_iso") == virtioIso, "virtio_win_iso persisted");

                // 2. Test DisksAndDriversDialog in Light theme: add items, toggle autounattend, apply
                Theme.SetMode(ThemeMode.Light);
                var vmCtx = J.O(
                    "disk_path", Path.Combine(root, "main.qcow2"),
                    "iso_path", Path.Combine(root, "test.iso"),
                    "disk_bus", "virtio",
                    "launch_profile", "whpx-windows",
                    "vga", "std",
                    "extra_args", new object[0]
                );
                object[] appliedMedia = null;
                bool appliedAuto = false;
                using (var dlg = new DisksAndDriversDialog(backend, vmCtx, new object[0], false)) {
                    dlg.Show();
                    Application.DoEvents();
                    Check(!dlg.AutounattendCheck.Enabled, "autounattend disabled when no driver ISO attached");
                    dlg.AddMediaItem(J.O("kind", "iso", "path", virtioIso, "readonly", true, "bus", "auto"));
                    dlg.AddMediaItem(J.O("kind", "disk", "path", extraDisk, "readonly", true, "bus", "virtio"));
                    dlg.AddMediaItem(J.O("kind", "floppy", "path", floppyImg, "readonly", true, "bus", "floppy"));
                    dlg.AddMediaItem(J.O("kind", "folder", "path", drvDir, "readonly", true, "bus", "auto"));
                    Application.DoEvents();
                    Check(dlg.MediaList.Items.Count == 4, "4 extra media items listed");
                    Check(dlg.AutounattendCheck.Enabled, "autounattend enabled with virtio + ISO");
                    dlg.AutounattendCheck.Checked = true;
                    Application.DoEvents();
                    Capture(dlg, Path.Combine(outDir, "disks-drivers-light.png"));
                    dlg.ApplyChanges();
                    Check(dlg.DialogResult == DialogResult.OK, "Apply returns OK");
                    appliedMedia = dlg.ResultMedia;
                    appliedAuto = dlg.ResultAutounattend;
                }
                Check(appliedMedia != null && appliedMedia.Length == 4, "Apply returned 4 items");
                Check(appliedAuto, "Apply returned autounattend=true");

                // 3. Test SummaryText formatting
                string summary = DisksAndDriversDialog.SummaryText(appliedMedia, appliedAuto);
                Check(summary.Contains("virtio-win.iso"), "Summary contains virtio-win.iso");
                Check(summary.Contains("4"), "Summary shows count 4");

                // 4. Test Dark theme + Cancel leaves original untouched + SATA disables autounattend & shows warning
                Theme.SetMode(ThemeMode.Dark);
                var sataCtx = new Dictionary<string, object>(vmCtx);
                sataCtx["disk_bus"] = "sata";
                sataCtx["launch_profile"] = "whpx";
                using (var dlg = new DisksAndDriversDialog(backend, sataCtx, appliedMedia, true)) {
                    dlg.Show();
                    Application.DoEvents();
                    Check(!dlg.AutounattendCheck.Enabled, "SATA disables autounattend");
                    Check(!dlg.AutounattendCheck.Checked, "SATA unchecks autounattend");
                    Check(dlg.WarningLabel.Text.Contains("WHPX"), "SATA + WHPX shows compatibility warning");
                    Capture(dlg, Path.Combine(outDir, "disks-drivers-dark.png"));
                    dlg.MediaList.SelectedIndex = 0;
                    dlg.RemoveSelected();
                    Check(dlg.MediaList.Items.Count == 3, "RemoveSelected removes item in draft");
                    dlg.CancelChanges();
                    Check(dlg.DialogResult == DialogResult.Cancel, "Cancel returns Cancel");
                    Check(dlg.ResultMedia == null, "Cancel does not emit ResultMedia");
                }
                Check(appliedMedia.Length == 4, "Original media array unchanged after Cancel");

                // 5. Verify whpx-windows profile is present in LaunchProfileDialog and Value() handles Items.Clear() (SelectedIndex == -1)
                using (var sel = LaunchProfiles.Selector()) {
                    string seenDuringClear = null;
                    sel.SelectedIndexChanged += (s, e) => { seenDuringClear = LaunchProfiles.Value(sel); };
                    sel.Items.Clear();
                    Check(!String.IsNullOrEmpty(seenDuringClear), "LaunchProfiles.Value must not throw when SelectedIndex == -1");
                }
                using (var profDlg = new LaunchProfileDialog(backend, "whpx-windows")) {
                    profDlg.Show();
                    Application.DoEvents();
                    profDlg.Close();
                }

                // Restore Light preference
                Theme.SetMode(ThemeMode.Light);
            }
            return 0;
        } catch (Exception error) {
            File.WriteAllText(Path.Combine(outDir, "disksdrivers-error.txt"), error.ToString());
            return 1;
        }
    }
}

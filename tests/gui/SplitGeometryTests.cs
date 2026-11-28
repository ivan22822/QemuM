using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

static class SplitGeometryTests {
    static int checks;
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr buttons, IntPtr point);

    static void Check(bool ok, string description) {
        if (!ok) throw new InvalidOperationException(description);
        checks++;
    }

    static void Invoke(WorkspaceSplit split, string method, EventArgs args) {
        typeof(WorkspaceSplit).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(split, new object[] { args });
    }

    static void Press(WorkspaceSplit split, Keys key) {
        var args = new KeyEventArgs(key);
        Invoke(split, "OnKeyDown", args);
        Check(args.Handled, "keyboard resizing handles the arrow");
    }

    static void Drag(WorkspaceSplit split, int offset) {
        const int mouseDown = 0x0201, mouseMove = 0x0200, mouseUp = 0x0202, left = 1;
        int x = split.SplitterRectangle.X, y = split.ClientSize.Height / 2;
        var start = new IntPtr((y << 16) | x);
        var end = new IntPtr((y << 16) | (x + offset));
        SendMessage(split.Handle, mouseDown, new IntPtr(left), start);
        SendMessage(split.Handle, mouseMove, new IntPtr(left), end);
        SendMessage(split.Handle, mouseUp, IntPtr.Zero, end);
    }

    static int Upper(WorkspaceSplit split) {
        return split.ClientSize.Width - split.Panel2MinSize - split.SplitterWidth;
    }

    static void ExpectPosition(WorkspaceSplit split, int expected, string description) {
        Check(split.SplitterDistance == expected, description + ": distance=" + split.SplitterDistance +
            ", expected=" + expected + ", bounds=" + split.Panel1MinSize + ".." + Upper(split));
        Check(split.Panel1.Width >= split.Panel1MinSize && split.Panel2.Width >= split.Panel2MinSize,
            description + ": both panels retain their minimum widths");
    }

    static WorkspaceSplit FirstSplit(Form form) {
        return form.Controls.OfType<WorkspaceSplit>().Single();
    }

    static void ResizeClient(Form form, int width, int height) {
        form.ClientSize = new Size(width, height);
        Application.DoEvents();
    }

    static void MinimizeAndRestore(Form form) {
        form.WindowState = FormWindowState.Minimized;
        Application.DoEvents();
        Check(form.WindowState == FormWindowState.Minimized, "WinForms received minimize");
        form.WindowState = FormWindowState.Normal;
        Application.DoEvents();
    }

    static void Library(string root) {
        var path = Path.Combine(root, "stand-library-ui.json");
        File.WriteAllText(path, "{\"width\":9999}");
        using (var main = new MainWindow(root, null, false, false)) {
            main.Show();
            Application.DoEvents();
            var split = FirstSplit(main);
            ExpectPosition(split, 380, "saved oversized width is limited on first show");
            main.MinimumSize = Size.Empty;
            ResizeClient(main, 625, 650);
            ExpectPosition(split, Upper(split), "a narrow client fits both panels");
            Press(split, Keys.Right);
            Check(split.PreferredWidth == 9999, "a blocked move preserves the logical preference");
            ResizeClient(main, 570, 650);
            Press(split, Keys.Left);
            Check(split.PreferredWidth == 9999, "an empty range ignores the key without setting a distance");
            ResizeClient(main, 1000, 720);
            ExpectPosition(split, 380, "widening restores the preferred width within library limits");
            MinimizeAndRestore(main);
            ExpectPosition(split, 380, "restoring after minimize");
            Press(split, Keys.Left);
            ExpectPosition(split, 364, "valid keyboard move records the chosen width");
            ResizeClient(main, 625, 650);
            main.Close();
        }
        var persisted = J.Json().DeserializeObject(File.ReadAllText(path));
        Check(J.N(persisted, "width") == 364, "closing while constrained saves the user preference");
        using (var main = new MainWindow(root, null, false, false)) {
            main.Show();
            Application.DoEvents();
            ExpectPosition(FirstSplit(main), 364, "a fresh instance restores the saved logical width");
            main.Close();
        }
    }

    static void Editor() {
        var stand = J.O("id", "test", "name", "Test", "members", new object[0], "order", new object[0]);
        using (var editor = new StandNetworkEditorWindow(stand, name => null, (window, draft) => { })) {
            editor.Show();
            Application.DoEvents();
            var split = FirstSplit(editor);
            ExpectPosition(split, 548, "network editor opens at its existing default");
            Press(split, Keys.Right);
            ExpectPosition(split, 564, "network editor moves by its keyboard step");
            Drag(split, 19);
            ExpectPosition(split, 583, "network editor can commit a native mouse drag");
            editor.MinimumSize = Size.Empty;
            ResizeClient(editor, 820, 660);
            ExpectPosition(split, Upper(split), "network editor preserves both panels when narrow");
            var validDrag = new SplitterCancelEventArgs(0, 0, 404, 0);
            split.OnSplitterMoving(validDrag);
            Check(!validDrag.Cancel, "drag inside the available range is accepted");
            var invalidDrag = new SplitterCancelEventArgs(0, 0, Upper(split) + 1, 0);
            split.OnSplitterMoving(invalidDrag);
            Check(invalidDrag.Cancel, "drag beyond the right panel minimum is rejected");
            ResizeClient(editor, 690, 660);
            Press(split, Keys.Right);
            var narrowDrag = new SplitterCancelEventArgs(0, 0, 420, 0);
            split.OnSplitterMoving(narrowDrag);
            Check(narrowDrag.Cancel && split.PreferredWidth == 583, "an impossible layout blocks drag and retains preference");
            ResizeClient(editor, 1150, 730);
            MinimizeAndRestore(editor);
            ExpectPosition(split, 583, "a usable layout restores the editor width");
            editor.Close();
        }
    }

    static void Scale() {
        using (var form = new Form { ClientSize = new Size(1240, 500) })
        using (var split = new WorkspaceSplit { Dock = DockStyle.Fill, Size = new Size(1000, 400),
                SplitterWidth = 1, Panel1MinSize = 195, Panel2MinSize = 420 }) {
            split.ConfigureWidth(() => 238, 300, 220, 380);
            form.Controls.Add(split);
            form.Show();
            Application.DoEvents();
            ExpectPosition(split, 300, "96 dpi baseline");
            split.Scale(new SizeF(1.25F, 1.25F));
            ExpectPosition(split, 375, "125 percent synthetic scale");
            split.Scale(new SizeF(1.2F, 1.2F));
            ExpectPosition(split, 450, "150 percent synthetic scale applies preference once");
            split.Scale(new SizeF(2F / 3, 2F / 3));
            ExpectPosition(split, 300, "return to original scale retains preference");
            form.Close();
        }
    }

    [STAThread]
    static int Main(string[] args) {
        try {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Program.TestMode = true;
            Library(args[0]);
            Editor();
            Scale();
            File.WriteAllText(Path.Combine(args[1], "split-geometry-results.txt"), "PASS " + checks);
            return 0;
        } catch (Exception error) {
            File.WriteAllText(Path.Combine(args[1], "split-geometry-error.txt"), error.ToString());
            return 1;
        }
    }
}

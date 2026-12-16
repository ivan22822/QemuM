using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Compile with tools/build.py: compile_program(exe, "ThemeTests", [test], manifest=GUI/"app.manifest").
// ThemeTests.exe <result.txt>. No backend, guests or persistent system settings.
static class ThemeTests {
    [DllImport("user32.dll")] static extern int GetGuiResources(IntPtr process, int kind);
    sealed class FirstPaint : NativeWindow {
        readonly Form window;
        public bool Seen, Correct;
        public FirstPaint(Form form){
            window=form;
            if(form.IsHandleCreated)AssignHandle(form.Handle);
            else form.HandleCreated+=(s,e)=>AssignHandle(form.Handle);
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hwnd,int message,IntPtr w,IntPtr l);
        internal void PaintIfOccluded(){
            // Off-screen windows may receive no WM_PAINT until exposed.
            if(!Seen)SendMessage(window.Handle,15,IntPtr.Zero,IntPtr.Zero);
        }
        protected override void WndProc(ref Message message){
            if(message.Msg==15&&!Seen){
                Seen=true;
                Correct=window.BackColor==Theme.Bg&&window.ForeColor==Theme.Text;
            }
            base.WndProc(ref message);
        }
    }
    static string log;
    static void Write(string line) { File.AppendAllText(log,line+Environment.NewLine); }
    static void Check(bool success,string detail) { if(!success)throw new Exception(detail); }
    static IEnumerable<Control> All(Control parent) {
        foreach(Control child in parent.Controls) {
            yield return child;
            foreach(var nested in All(child))yield return nested;
        }
    }
    static Button ActionButton(Control parent,string label) {
        return All(parent).OfType<Button>().Single(b=>b.Text==label&&b.Visible&&b.Enabled);
    }
    static int Gdi() {
        Application.DoEvents();
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        using(var process=Process.GetCurrentProcess())return GetGuiResources(process.Handle,0);
    }
    static void OpenProfile(string path) {
        Environment.SetEnvironmentVariable("QEMUM_DATA_DIR",path);
        Theme.Initialize(path);
    }
    static void Profiles(string root,string path) {
        OpenProfile(root);
        Check(Theme.Mode==ThemeMode.Light&&!File.Exists(path),"A new or legacy profile starts light without writing");
        Theme.SetMode(ThemeMode.Dark);
        Check(!File.Exists(path),"A preview created a settings file");
        Theme.Save();Theme.Shutdown();
        string other=Directory.CreateDirectory(Path.Combine(root,"other")).FullName;
        string otherPath=Path.Combine(other,"qemum-theme.txt");
        OpenProfile(other);
        Check(Theme.Mode==ThemeMode.Light,"The second portable profile inherited the first");
        Theme.SetMode(ThemeMode.System);Theme.Save();Theme.Shutdown();
        OpenProfile(other);
        Check(Theme.Mode==ThemeMode.System,"System mode was not restored");
        Theme.Shutdown();
        File.WriteAllText(otherPath,"unknown-value");
        OpenProfile(other);
        Check(Theme.Mode==ThemeMode.Light&&File.ReadAllText(otherPath)=="unknown-value","Invalid preference fallback");
        Theme.Shutdown();
        OpenProfile(root);
        Check(Theme.Mode==ThemeMode.Dark&&File.ReadAllText(path).Trim()=="Dark","Independent profile restore");
        Write("PASS missing, invalid, portable profiles, explicit dark, system mode persistence");

        // A locked destination must not lose the previous preference or leave a partial value.
        Theme.SetMode(ThemeMode.Light);
        bool rejected=false;
        using(File.Open(path,FileMode.Open,FileAccess.Read,FileShare.None)) {
            try { Theme.Save(); }
            catch(IOException) { rejected=true; }
            catch(UnauthorizedAccessException) { rejected=true; }
        }
        Check(rejected&&File.ReadAllText(path).Trim()=="Dark","Locked settings file was not preserved");
        Theme.SetMode(ThemeMode.Dark);
        Write("PASS locked destination leaves the last committed preference intact");
    }
    static void SelectPreview(AppearanceDialog dialog,MainWindow main) {
        var choice=All(dialog).OfType<ThemedSelector>().Single(c=>c.Items.Contains("Как в Windows"));
        choice.SelectedItem="Светлая";
        Check(Theme.Mode==ThemeMode.Light&&(Theme.HighContrast||!Theme.IsDark),"Light preview");
        choice.SelectedItem="Как в Windows";
        Check(Theme.Mode==ThemeMode.System,"System preview");
        choice.SelectedItem="Тёмная";
        Check(Theme.Mode==ThemeMode.Dark&&(Theme.HighContrast||Theme.IsDark),"Dark preview");
        choice.SelectedItem="Светлая";
        Check(Theme.Mode==ThemeMode.Light&&main.BackColor==Theme.Bg&&dialog.BackColor==Theme.Bg,
              "Both the owner and the settings window must repaint immediately");
    }

    // Exercise the real service route, including the nested WinForms modal loop.
    static void Service(MainWindow main) {
        bool tileClicked=false,finished=false;
        using(var timer=new Timer{Interval=80}) {
            timer.Tick+=(sender,args)=>{
                var forms=Application.OpenForms.Cast<Form>().ToArray();
                var dialog=forms.OfType<AppearanceDialog>().FirstOrDefault(f=>f.Visible);
                if(dialog!=null) {
                    timer.Stop();SelectPreview(dialog,main);
                    ActionButton(dialog,"Отмена").PerformClick();finished=true;
                    foreach(var window in forms.Where(f=>f!=main&&f!=dialog&&f.Visible))window.Close();
                } else if(!tileClicked) {
                    var tile=forms.SelectMany(All).OfType<ReferenceServiceTile>()
                        .FirstOrDefault(t=>t.Text=="Настройки приложения"&&t.Visible);
                    if(tile!=null) {
                        Check(tile.Enabled,"Appearance preferences unavailable");
                        tileClicked=true;
                        tile.BeginInvoke((Action)tile.PerformClick);
                    }
                }
            };
            timer.Start();ActionButton(main,"Сервис").PerformClick();
            Application.DoEvents();
        }
        Check(tileClicked&&finished&&Theme.Mode==ThemeMode.Dark,"Service > appearance > cancel");
    }
    static void TestDialog(MainWindow main,string path,string action) {
        using(var dialog=new AppearanceDialog()) {
            dialog.Shown+=(s,e)=>dialog.BeginInvoke((Action)(()=>{
                SelectPreview(dialog,main);
                Check(File.ReadAllText(path).Trim()=="Dark","Preview wrote to disk");
                if(action=="Esc") {
                    var processKey=typeof(MotionDialog).GetMethod("ProcessDialogKey",BindingFlags.NonPublic|BindingFlags.Instance);
                    processKey.Invoke(dialog,new object[]{Keys.Escape});
                } else if(action=="Close")dialog.Close();
                else ActionButton(dialog,action).PerformClick();
            }));
            dialog.ShowDialog(main);
        }
        var expected=action=="Применить"?ThemeMode.Light:ThemeMode.Dark;
        Check(Theme.Mode==expected&&main.BackColor==Theme.Bg&&File.ReadAllText(path).Trim()==expected.ToString(),
              "Incorrect preview commit/rollback for "+action);
    }

    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr handle,int attribute,out int value,int size);
    static void Caption(MainWindow main) {
        foreach(var mode in new[]{ThemeMode.Light,ThemeMode.Dark,ThemeMode.System}) {
            Theme.SetMode(mode);
            Application.DoEvents();
            int value;
            if(!Theme.HighContrast&&DwmGetWindowAttribute(main.Handle,35,out value,4)==0) {
                Check(value==System.Drawing.ColorTranslator.ToWin32(Theme.Bg),"DWM caption colour");
                Write("PASS DWM "+mode+" background="+Theme.Bg.Name);
            } else if(!Theme.HighContrast&&Theme.Caption(main)) {
                Write("PASS DWM "+mode+" caption and text accepted by Windows; readback unavailable");
            } else Write("SKIP unsupported DWM attribute 35 or high contrast");
            if(mode==ThemeMode.System&&!Theme.HighContrast){
                var valueFromWindows=Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize","AppsUseLightTheme",null);
                Check(Theme.IsDark==Object.Equals(valueFromWindows,0),"System preference");
            }
        }
        Theme.SetMode(ThemeMode.Light);
    }
    sealed class SampleButton : PolarButton {
        public void EnterButton(){base.OnMouseEnter(EventArgs.Empty);}
        public void Press(){base.OnMouseDown(new MouseEventArgs(MouseButtons.Left,1,7,7,0));}
        public void Release(){base.OnMouseLeave(EventArgs.Empty);}
        public int Sample(){
            using(var bitmap=new System.Drawing.Bitmap(Width,Height)){
                DrawToBitmap(bitmap,ClientRectangle);
                return bitmap.GetPixel(Width/2,Height/2).ToArgb();
            }
        }
    }
    static void States() {
        using(var form=new SmoothForm()){
            Theme.Form(form,500,310);
            var button=new SampleButton{Primary=true,Width=150,Height=48};
            var input=Theme.Input("тест");
            input.Dock=DockStyle.Bottom;
            var choice=Theme.Combo("Тест 1","Тест 2");
            choice.Dock=DockStyle.Bottom;
            form.Controls.AddRange(new Control[]{button,input,choice});
            form.Show();Application.DoEvents();
            foreach(var mode in new[]{ThemeMode.Dark,ThemeMode.Light}){
                Theme.SetMode(mode);Application.DoEvents();
                button.Enabled=true;input.Input.Focus();
                Check(button.Sample()==Theme.Accent.ToArgb(),"Default fill");
                button.EnterButton();
                Check(button.Sample()==Theme.AccentHover.ToArgb(),"Hover fill");
                button.Press();
                Check(button.Sample()==Theme.AccentPressed.ToArgb(),"Pressed fill");
                button.Release();button.Enabled=false;
                Check(button.Sample()==Theme.Card.ToArgb(),"Disabled fill");
            }
            choice.ShowChoices();
            var popup=(ToolStripDropDown)typeof(ThemedSelector).GetField("popup",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(choice);
            try {
                Theme.SetMode(ThemeMode.Dark);Application.DoEvents();
                Check(popup.Visible&&popup.BackColor==Theme.Border&&choice.SelectedIndex==0,"Open drop-down theme");
            } finally {popup.Close();}
            form.Close();
        }
        Theme.SetMode(ThemeMode.Light);
        Write("PASS default, hover, pressed, disabled in both themes and switch with open drop-down");
    }

    static void Stress(MainWindow main) {
        const string name="ubuntu-desktop";
        var data=J.V(main.Row(name),"data");
        var source=J.O("data",data,"raw",J.Json().Serialize(data),"network_view",J.O("adapters",new object[0]));
        using(var edit=new EditDialog(main,name,source)) {
            edit.Show(main);Application.DoEvents();
            var deck=All(edit).OfType<PageDeck>().Single();
            var json=deck.Pages.Single(p=>p.Text=="Конфигурация JSON");
            deck.SelectedPage=json;Application.DoEvents();
            var editor=All(json).OfType<ThemedEditor>().Single();
            // The draft is deliberately incomplete. Theme changes must not parse, replace or save it.
            string draft="{\r\n"+String.Concat(Enumerable.Repeat("  \"черновик\": 123,\r\n",250));
            editor.Text=draft;edit.Activate();editor.Focus();editor.Input.Select(draft.Length-28,6);
            editor.ScrollToCaret();Application.DoEvents();
            bool focused=editor.Input.Focused;
            if(!focused)Write("SKIP native foreground focus unavailable in this desktop session");
            int caret=editor.Input.SelectionStart,scroll=editor.ScrollBar.Value;
            IntPtr hwnd=editor.Input.Handle;
            Check(scroll>0&&editor.Input.SelectionLength==6,"Scroll and selection fixture did not initialize");
            int warm=0;
            for(int i=0;i<24;i++) {
                Theme.SetMode(i%2==0?ThemeMode.Dark:ThemeMode.Light);
                Application.DoEvents();
                Check(main.BackColor==Theme.Bg&&edit.BackColor==Theme.Bg&&editor.Input.BackColor==Theme.Field,
                      "Stale editor or owner background on switch "+i);
                Check(editor.Input.Handle==hwnd&&editor.Text==draft&&editor.Input.SelectionStart==caret&&
                      editor.Input.SelectionLength==6&&editor.ScrollBar.Value==scroll&&deck.SelectedPage==json,
                      "Lost HWND, unfinished draft, selection, scroll or tab on switch "+i);
                Check(!focused||editor.Input.Focused,"Focus lost on switch "+i);
                Check(main.Rows.Count==4&&main.Backend==null&&main.TestError==null,"Demo list or backend state changed");
                if(i==3)warm=Gdi();
            }
            int after=Gdi();
            Write("GDI warm="+warm+" after20="+after+" delta="+(after-warm));
            Check(warm>0&&after<=warm+12,"Unexpected GDI growth while switching");
            Write("PASS 20 switches with open VM library and JSON editor, selection, caret, scroll, HWND; focus="+focused);
            edit.Close();
        }
        Theme.SetMode(ThemeMode.Dark);Theme.SetMode(ThemeMode.Light);Application.DoEvents();
        Check(!Application.OpenForms.OfType<EditDialog>().Any(),"Closed editor still open");
    }

    static void Relaunch(string root) {
        var info=new ProcessStartInfo(Application.ExecutablePath,"--read-dark \""+root+"\""){UseShellExecute=false};
        using(var child=Process.Start(info)) {
            if(!child.WaitForExit(15000)){child.Kill();throw new TimeoutException("Theme preference reader");}
            Check(child.ExitCode==0,"A fresh GUI process did not restore dark mode");
        }
        Write("PASS dark preference restored in a fresh test process");
    }
    [STAThread] static int Main(string[] args) {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Program.TestMode=true;
        if(args.Length==2&&args[0]=="--read-dark") {
            try { OpenProfile(args[1]);return Theme.Mode==ThemeMode.Dark&&(Theme.HighContrast||Theme.IsDark)?0:1; }
            finally { Theme.Shutdown(); }
        }
        if(args.Length!=1)return 2;
        log=Path.GetFullPath(args[0]);Directory.CreateDirectory(Path.GetDirectoryName(log));
        File.WriteAllText(log,"QemuM ThemeTests"+Environment.NewLine);
        string root=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"QemuM-theme-"+Guid.NewGuid().ToString("N"))).FullName;
        string path=Path.Combine(root,"qemum-theme.txt");
        using(var limit=new System.Threading.Timer(_=>{
            try { Write("FAIL timeout in GUI test"); } finally { Environment.Exit(3); }
        },null,90000,System.Threading.Timeout.Infinite)) {
            try {
                Profiles(root,path);Relaunch(root);
                using(var main=new MainWindow(root,null,true,false)) {
                    Check(Theme.Mode==ThemeMode.Dark&&main.BackColor==Theme.Bg,"Initial main palette");
                    var probe=new FirstPaint(main);
                    main.Show();main.Demo();main.Refresh();Application.DoEvents();
                    probe.PaintIfOccluded();Check(probe.Seen&&probe.Correct,"First WM_PAINT palette");probe.ReleaseHandle();
                    using(var child=new AppearanceDialog()){
                        Check(child.BackColor==Theme.Bg,"Initial child palette");
                        var childProbe=new FirstPaint(child);
                        child.Show(main);child.Refresh();Application.DoEvents();
                        Check(child.BackColor==Theme.Bg,"Shown child palette");
                        childProbe.PaintIfOccluded();Check(childProbe.Seen&&childProbe.Correct,"Child WM_PAINT palette");childProbe.ReleaseHandle();
                        child.Close();
                    }
                    Write("PASS dark startup palette before Show and at first WM_PAINT of MainWindow and AppearanceDialog");
                    Write("DeviceDpi="+main.DeviceDpi+" highContrast="+Theme.HighContrast);
                    Service(main);
                    Check(File.ReadAllText(path).Trim()=="Dark","Cancel modified persisted value");
                    foreach(var action in new[]{"Esc","Close","Применить"})TestDialog(main,path,action);
                    Write("PASS Service > appearance, preview, Cancel, Esc, close, Apply");
                    Caption(main);States();Stress(main);main.Close();
                }
                Write("GDI after windows closed="+Gdi());
                Check(Application.OpenForms.Count==0&&File.ReadAllText(path).Trim()=="Light","Open windows or unsaved changes");
                Write("PASS");return 0;
            } catch(Exception error) { Write("FAIL "+error);return 1; }
            finally { Theme.Shutdown();Directory.Delete(root,true); }
        }
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

// Only controls keeping colours outside BackColor / ForeColor need this hook.
interface IThemeAware { void RefreshTheme(); }

static partial class Theme {
    static string preferencePath;
    static bool listening;
    static volatile Form dispatcher;
    static readonly List<WeakReference> windows=new List<WeakReference>();
    static Dictionary<Color,Role> previous;
    public static ThemeMode Mode {get; private set;}
    public static int Version {get; private set;}
    public static event EventHandler Changed;

    public static void Initialize(string root) {
        preferencePath=Path.Combine(root,"qemum-theme.txt");
        SetMode(ReadMode(preferencePath));
        if(!listening){
            try { SystemEvents.UserPreferenceChanged+=PreferencesChanged; listening=true; }
            catch(InvalidOperationException){} catch(ExternalException){}
        }
    }

    public static void Shutdown() {
        if(listening)SystemEvents.UserPreferenceChanged-=PreferencesChanged;
        listening=false;dispatcher=null;
    }

    // One small file in the active data root. A failed write never replaces
    // the old choice with a partially written preference.
    public static void Save() {
        if(String.IsNullOrEmpty(preferencePath))throw new InvalidOperationException("Папка настроек не выбрана.");
        string temp=preferencePath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            System.IO.File.WriteAllText(temp,Mode.ToString());
            if(System.IO.File.Exists(preferencePath)){
                if((System.IO.File.GetAttributes(preferencePath)&FileAttributes.ReparsePoint)!=0)
                    throw new IOException("Файл настроек является ссылкой.");
                System.IO.File.Replace(temp,preferencePath,null);
            } else System.IO.File.Move(temp,preferencePath);
        } finally { if(System.IO.File.Exists(temp))System.IO.File.Delete(temp); }
    }

    static void PreferencesChanged(object sender,UserPreferenceChangedEventArgs args) {
        var target=dispatcher;
        if(target==null || !target.IsHandleCreated || target.IsDisposed)return;
        // The notification may arrive on SystemEvents' own thread. Re-read
        // Mode at dispatch time, even while a modal preview is open.
        try {target.BeginInvoke((Action)(()=>{if(listening)SetMode(Mode);}));}
        catch(InvalidOperationException){} // the last HWND closed during dispatch
    }

    static IEnumerable<Form> Windows() {
        windows.RemoveAll(entry=>!entry.IsAlive);
        return windows.Select(entry=>entry.Target as Form).Where(w=>w!=null&&!w.IsDisposed&&!w.Disposing).ToArray();
    }

    public static void SetMode(ThemeMode mode) {
        if(!Enum.IsDefined(typeof(ThemeMode),mode))mode=ThemeMode.System;
        bool contrast=SystemInformation.HighContrast;
        bool dark=ResolveDark(mode,contrast);
        Mode=mode;
        if(IsDark==dark && HighContrast==contrast && !contrast)return;
        previous=new Dictionary<Color,Role>();
        foreach(var role in Roles)if(!previous.ContainsKey(role.Value))previous.Add(role.Value,role);
        HighContrast=contrast;IsDark=dark;Version++;
        try {
            foreach(var form in Windows())if(form.Parent==null)RefreshTree(form);
            var changed=Changed;
            if(changed!=null)changed(null,EventArgs.Empty);
        } finally {previous=null;}
    }

    // Keep references weak. An unshown or embedded form can be constructed
    // and disposed without ever appearing in Application.OpenForms.
    public static void Attach(Form form) {
        form.BackColor=Bg;form.ForeColor=Text;
        var item=new WeakReference(form);
        windows.Add(item);
        // Apply the palette before the first handle and before every recreated handle paints.
        form.HandleCreated+=(s,e)=>{
            form.BackColor=Bg;form.ForeColor=Text;
            UiTypography.InitializeDpi(form.DeviceDpi);
            if(dispatcher==null||dispatcher.IsDisposed||form is MainWindow)dispatcher=form;
            Caption(form);
        };
        form.Disposed+=(s,e)=>{
            windows.Remove(item);
            if(dispatcher==form)dispatcher=Windows().FirstOrDefault(w=>w.IsHandleCreated);
        };
        bool initialized=false;
        form.Load+=(s,e)=>{
            if(form.TopLevel&&!initialized)FitInitialDpi(form);
            initialized=true;
            WatchNative(form,form.DeviceDpi);
            Caption(form);
        };
    }

    static void FitInitialDpi(Form form) {
        // These code-built forms have no designer AutoScaleDimensions.
        // Set the design baseline once, after all child controls exist.
        if(form.DeviceDpi<=96 || form.AutoScaleMode!=AutoScaleMode.Dpi)return;
        var work=Screen.FromControl(form).WorkingArea;
        var old=form.Bounds;
        float scale=form.DeviceDpi/96F;
        form.Scale(new SizeF(scale,scale));
        form.MinimumSize=new Size(Math.Min(work.Width,form.MinimumSize.Width),Math.Min(work.Height,form.MinimumSize.Height));
        form.Size=new Size(Math.Min(work.Width,form.Width),Math.Min(work.Height,form.Height));
        if(work.IntersectsWith(old)){
            int x=old.Left+(old.Width-form.Width)/2,y=old.Top+(old.Height-form.Height)/2;
            form.Location=new Point(Math.Max(work.Left,Math.Min(x,work.Right-form.Width)),Math.Max(work.Top,Math.Min(y,work.Bottom-form.Height)));
        }
    }

    // Only touch locally assigned UI colours. Inherited values must keep
    // following their parent (e.g. recycled rows). Images are never sampled.
    sealed class Bindings {
        internal Role Background,Foreground;
        internal bool Watched;
        internal int Updated=-1;
    }
    static readonly ConditionalWeakTable<Control,Bindings> bindings=new ConditionalWeakTable<Control,Bindings>();

    static Role Resolve(Color value,Role remembered) {
        if(remembered!=null && remembered.Value==value)return remembered;
        Role role;
        if(previous!=null && previous.TryGetValue(value,out role)){
            // Several roles intentionally share the same system colour in
            // high contrast. Recover their individual identities on exit.
            if(value.IsSystemColor && remembered!=null)return remembered;
            return role;
        }
        return null;
    }

    public static void RefreshTree(Control root) {
        if(root==null || root.IsDisposed || root.Disposing)return;
        var entry=bindings.GetOrCreateValue(root);
        if(previous!=null && entry.Updated==Version)return;
        entry.Updated=Version;
        if(previous!=null){
            var properties=TypeDescriptor.GetProperties(root);
            if(properties["BackColor"].ShouldSerializeValue(root)){
                entry.Background=Resolve(root.BackColor,entry.Background);
                if(entry.Background!=null)root.BackColor=entry.Background.Value;
            }
            if(properties["ForeColor"].ShouldSerializeValue(root)){
                entry.Foreground=Resolve(root.ForeColor,entry.Foreground);
                if(entry.Foreground!=null)root.ForeColor=entry.Foreground.Value;
            }
        }
        var form=root as Form;
        if(form!=null)Caption(form);
        if(IsNative(root))StyleNative(root,EventArgs.Empty);
        var aware=root as IThemeAware;
        if(aware!=null)aware.RefreshTheme();
        foreach(Control child in root.Controls.Cast<Control>().ToArray())RefreshTree(child);
        root.Invalidate();
    }

    static bool IsNative(Control control) {
        var area=control as ScrollableControl;
        return control is TextBoxBase || control.GetType()==typeof(CheckBox) || control is RadioButton ||
            (area!=null&&area.AutoScroll);
    }
    static void WatchNative(Control root,int dpi) {
        var state=bindings.GetOrCreateValue(root);
        if(state.Watched)return;
        state.Watched=true;
        root.ControlAdded+=(s,e)=>WatchNative(e.Control,root.DeviceDpi);
        if(IsNative(root)){
            // The native EDIT HWND consumes physical pixels directly. Give it
            // a matching physical size so that its text matches TextRenderer.
            var edit=root as TextBoxBase;
            if(edit!=null && dpi!=96 && edit.Font.Unit==GraphicsUnit.Pixel){
                var font=new Font(edit.Font.FontFamily,edit.Font.Size*dpi/96F,edit.Font.Style,GraphicsUnit.Pixel);
                edit.Font=font;
                edit.Disposed+=(s,e)=>font.Dispose();
            }
            root.HandleCreated+=StyleNative;
            StyleNative(root,EventArgs.Empty);
        }
        foreach(Control child in root.Controls)WatchNative(child,dpi);
    }
    [DllImport("uxtheme.dll",CharSet=CharSet.Unicode)]
    static extern int SetWindowTheme(IntPtr handle,string theme,string classes);
    static void StyleNative(object sender,EventArgs args) {
        var control=(Control)sender;
        if(!control.IsHandleCreated||control.IsDisposed)return;
        try { SetWindowTheme(control.Handle,IsDark&&!HighContrast?"DarkMode_Explorer":null,null); }
        catch(DllNotFoundException){}catch(EntryPointNotFoundException){}
    }

    static string WrapTip(string value) {
        // Give DrawText a break opportunity in a path or a long identifier
        // without altering the underlying value, edit selection or clipboard.
        if(String.IsNullOrEmpty(value)||value.Length<44)return value;
        var output=new System.Text.StringBuilder();
        int run=0;
        foreach(char c in value) {
            if(Char.IsWhiteSpace(c))run=0;
            if(run>=40&&!Char.IsLowSurrogate(c)){output.Append('\n');run=0;}
            output.Append(c);run++;
            if((c=='\\'||c=='/')&&run>=26){output.Append('\n');run=0;}
        }
        return output.ToString();
    }
    public static ToolTip ToolTip(IContainer owner=null) {
        var tip=owner==null?new System.Windows.Forms.ToolTip():new System.Windows.Forms.ToolTip(owner);
        tip.OwnerDraw=true;
        const TextFormatFlags flags=TextFormatFlags.NoPrefix|TextFormatFlags.WordBreak|TextFormatFlags.VerticalCenter;
        tip.Popup+=(s,e)=>{
            var control=e.AssociatedControl;
            if(control==null)return;
            int width=Math.Min(620*control.DeviceDpi/96,Screen.FromControl(control).WorkingArea.Width-40);
            Size text=TextRenderer.MeasureText(WrapTip(tip.GetToolTip(control)),SystemFonts.MessageBoxFont,new Size(Math.Max(100,width),0),flags);
            e.ToolTipSize=new Size(text.Width+18,text.Height+12);
        };
        tip.Draw+=(s,e)=>{
            e.Graphics.Clear(Surface);
            using(var border=new Pen(Border))e.Graphics.DrawRectangle(border,0,0,e.Bounds.Width-1,e.Bounds.Height-1);
            TextRenderer.DrawText(e.Graphics,WrapTip(e.ToolTipText),SystemFonts.MessageBoxFont,Rectangle.Inflate(e.Bounds,-8,-5),Text,flags);
        };
        return tip;
    }
}

// The native marquee ignores BackColor under visual styles.
sealed class ThemeProgressBar : ProgressBar {
    float offset;
    public ThemeProgressBar(){
        SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);
    }
    protected override void OnVisibleChanged(EventArgs args){
        base.OnVisibleChanged(args);
        if(!Visible){AnimationClock.Cancel(this);return;}
        var timer=System.Diagnostics.Stopwatch.StartNew();
        AnimationClock.Run(this,motion=>{
            offset=motion?(timer.ElapsedMilliseconds%1450)/1450F:.5F;
            Invalidate();return motion && Visible;
        });
    }
    protected override void OnPaint(PaintEventArgs e){
        e.Graphics.Clear(Theme.Line);
        if(Style!=ProgressBarStyle.Marquee){
            using(var fill=new SolidBrush(Theme.Accent))
                e.Graphics.FillRectangle(fill,0,0,Width*Value/Math.Max(1,Maximum),Height);
            return;
        }
        int size=Math.Max(1,Width/4);
        using(var fill=new SolidBrush(Theme.Accent))e.Graphics.FillRectangle(fill,(Width+size)*offset-size,0,size,Height);
    }
}

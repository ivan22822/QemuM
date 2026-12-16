using System;
using System.Collections.ObjectModel;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Keep the native edit HWND for IME, clipboard, selection and undo. The Windows
// cue banner always uses a system grey, independent of the field background.
sealed class FieldTextBox : TextBox {
    ToolTip fullText;
    string cue="";
    public string Cue { get {return cue;} set {cue=value??"";Invalidate();} }
    public FieldTextBox(){
        AutoSize=false;BorderStyle=BorderStyle.None;BackColor=Theme.Field;ForeColor=Theme.Text;
    }
    protected override void WndProc(ref Message message){
        base.WndProc(ref message);
        bool print=message.Msg==0x318 && message.WParam!=IntPtr.Zero; // WM_PRINTCLIENT
        if((message.Msg!=0xF&&!print)||!IsHandleCreated||IsDisposed)return;
        bool empty=TextLength==0;
        if(empty?cue.Length==0:Enabled||UseSystemPasswordChar||PasswordChar!='\0')return;
        using(var g=print?Graphics.FromHdc(message.WParam):Graphics.FromHwnd(Handle)){
            var area=ClientRectangle;
            if(!empty)using(var fill=new SolidBrush(BackColor))g.FillRectangle(fill,area);
            TextRenderer.DrawText(g,empty?cue:Text,Parent==null?Font:Parent.Font,area,Enabled?Theme.Muted:Theme.Disabled,
                TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
        }
    }
    protected override void OnMouseEnter(EventArgs e){
        base.OnMouseEnter(e);
        if(TextLength==0||UseSystemPasswordChar||PasswordChar!='\0')return;
        if(TextRenderer.MeasureText(Text,Font,Size.Empty,TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine).Width<=ClientSize.Width)return;
        if(fullText==null)fullText=Theme.ToolTip();
        fullText.SetToolTip(this,Text);
    }
    protected override void OnTextChanged(EventArgs e){
        if(fullText!=null)fullText.SetToolTip(this,null);
        base.OnTextChanged(e);if(TextLength==0)Invalidate();
    }
    protected override void OnResize(EventArgs e){base.OnResize(e);if(fullText!=null)fullText.SetToolTip(this,null);}
    protected override void Dispose(bool disposing){if(disposing&&fullText!=null){fullText.Dispose();fullText=null;}base.Dispose(disposing);}
}

static class InputChrome {
    public static void Draw(Graphics g,Control owner,int radius,bool focused,bool invalid=false,bool hoverFill=false){
        if(owner.Width<4||owner.Height<4)return;
        float dpi=owner.DeviceDpi/96F;
        var parent=owner.Parent;
        g.Clear(parent==null||parent.BackColor.A!=255?Theme.Bg:parent.BackColor);
        bool hover=owner.Enabled&&owner.IsHandleCreated&&owner.ClientRectangle.Contains(owner.PointToClient(Cursor.Position));
        Color border=!owner.Enabled?Theme.Line:invalid?Theme.Red:focused?Theme.Focus:hover?Theme.Muted:Theme.Border;
        int inset=focused?1:0;
        var box=new Rectangle(inset,inset,owner.Width-1-inset*2,owner.Height-1-inset*2);
        g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using(var path=Drawing.Rounded(box,(int)Math.Round(radius*dpi)))
        using(var fill=new SolidBrush(hoverFill&&hover&&!focused?Theme.Hover:owner.BackColor))
        using(var outline=new Pen(border,focused?2F:1F)){
            g.FillPath(fill,path);g.DrawPath(outline,path);
        }
    }
}

class FieldInput : UserControl {
    protected override CreateParams CreateParams{get{var value=base.CreateParams;value.ExStyle|=0x02000000;return value;}}
    protected readonly FieldTextBox input=new FieldTextBox();
    public string Placeholder {get{return input.Cue;}set{input.Cue=value;}}
    protected virtual bool InvalidValue {get{return false;}}
    public bool SearchIcon {get;set;}
    public int CornerRadius=Theme.ControlRadius;
    internal TextBox Input {get{return input;}}
    public override string Text {get{return input==null?base.Text:input.Text;}set{if(input==null)base.Text=value;else input.Text=value??"";}}
    public FieldInput(){
        SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
        Height=40;Dock=DockStyle.Fill;BackColor=Theme.Field;ForeColor=Theme.Text;Font=MotionPaint.Font("Segoe UI",12);TabStop=false;
        input.Font=Font;Controls.Add(input);
        input.MouseEnter+=(s,e)=>Invalidate();input.MouseLeave+=(s,e)=>Invalidate();
        input.TextChanged+=(sender,args)=>{OnTextChanged(EventArgs.Empty);Invalidate();};
        input.GotFocus+=(sender,args)=>Invalidate();input.LostFocus+=(sender,args)=>Invalidate();
        MouseDown+=(sender,args)=>input.Focus();
    }
    protected override void OnFontChanged(EventArgs e){base.OnFontChanged(e);if(input!=null)input.Font=Font;PerformLayout();}
    protected override void OnBackColorChanged(EventArgs e){base.OnBackColorChanged(e);if(input!=null)input.BackColor=BackColor;}
    protected override void OnForeColorChanged(EventArgs e){base.OnForeColorChanged(e);if(input!=null)input.ForeColor=ForeColor;}
    protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);Invalidate();}
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);Invalidate();}
    protected override void OnPaint(PaintEventArgs e){
        InputChrome.Draw(e.Graphics,this,CornerRadius,ContainsFocus,InvalidValue);
        float scale=DeviceDpi/96F;
        if(SearchIcon)using(var pen=new Pen(Enabled?Theme.Muted:Theme.Disabled,1.4F*scale)){
            int y=Height/2;e.Graphics.DrawEllipse(pen,12*scale,y-6*scale,9*scale,9*scale);
            e.Graphics.DrawLine(pen,20*scale,y+2*scale,25*scale,y+7*scale);
        }
    }
    public void Clear(){input.Clear();}
    public new bool Focus(){return input.Focus();}
    protected override void OnEnter(EventArgs e){base.OnEnter(e);input.Focus();}
    protected override void OnLayout(LayoutEventArgs e){base.OnLayout(e);if(input!=null){input.AccessibleName=AccessibleName;NativeInputLayout.Arrange(input,ClientSize,SearchIcon?34:12,InvalidValue&&Width>=80*DeviceDpi/96F?34:12,DeviceDpi);}}
}

static class NativeInputLayout {
    internal static void Arrange(TextBox input,Size client,int left,int right,int dpi){
        // Borderless single-line Edit HWNDs can clip Unbounded descenders at
        // PreferredHeight. Reserve real rasterization space instead of letting
        // AutoSize force that short height back after SetBounds.
        int inset=Math.Max(2,(int)Math.Ceiling(3*dpi/96F));
        int height=Math.Max(input.PreferredHeight,input.Font.Height)+2*inset;
        height=Math.Max(1,Math.Min(height,client.Height-2*inset));
        int top=(client.Height-height)/2;
        top=Math.Max(inset,Math.Min(top,client.Height-height-inset));
        left=(int)Math.Round(left*dpi/96F);right=(int)Math.Round(right*dpi/96F);
        input.SetBounds(left,top,Math.Max(1,client.Width-left-right),height);
    }
}

sealed class NumberInput : FieldInput {
    ToolTip errorTip;
    bool showError;
    public decimal Minimum {get;private set;}
    public decimal Maximum {get;private set;}
    bool TryValue(out int number){
        return Int32.TryParse(Text,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out number)&&number>=Minimum&&number<=Maximum;
    }
    protected override bool InvalidValue {get{int number;return !TryValue(out number);}}
    protected override void OnTextChanged(EventArgs e){
        bool invalid=InvalidValue;
        if(input!=null&&showError!=invalid){
            showError=invalid;
            input.AccessibleDescription=invalid?"Введи целое число от "+Minimum+" до "+Maximum+".":null;
            if(errorTip==null)errorTip=Theme.ToolTip();
            errorTip.SetToolTip(this,input.AccessibleDescription);
            PerformLayout();
        }
        base.OnTextChanged(e);
    }
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);
        float scale=DeviceDpi/96F;
        if(showError&&Enabled&&Width>=80*scale)
            ReferenceIcons.Draw(e.Graphics,"triangle-alert",new RectangleF(Width-26*scale,Height/2F-8*scale,16*scale,16*scale),Theme.Red);
    }
    protected override void Dispose(bool disposing){
        if(disposing&&errorTip!=null){errorTip.Dispose();errorTip=null;}
        base.Dispose(disposing);
    }
    public decimal Value {
        get{int value;if(!TryValue(out value))throw new InvalidOperationException((AccessibleName??"Число")+": введи целое число от "+Minimum+" до "+Maximum+".");return value;}
        set{if(value<Minimum||value>Maximum||Decimal.Truncate(value)!=value)throw new ArgumentOutOfRangeException("value");Text=value.ToString(System.Globalization.CultureInfo.InvariantCulture);}
    }
    public NumberInput(int value,int minimum,int maximum){Minimum=minimum;Maximum=maximum;Value=Math.Max(minimum,Math.Min(value,maximum));input.MaxLength=10;}
}

// One selector for fixed choices and editable model names. The popup belongs to
// the control and is reused until disposal, including after native auto-close.
sealed class ThemedSelector : UserControl,IThemeAware {
    public sealed class ItemCollection : Collection<object> {
        readonly ThemedSelector owner;
        internal ItemCollection(ThemedSelector owner){this.owner=owner;}
        public void AddRange(object[] items){
            foreach(object item in items)Items.Add(item);
            owner.ItemsChanged();
        }
        internal void ReplaceAll(object[] items){
            owner.SelectedIndex=-1;
            Items.Clear();
            AddRange(items);
        }
        protected override void InsertItem(int index,object item){base.InsertItem(index,item);owner.ItemsChanged();}
        protected override void ClearItems(){base.ClearItems();owner.SelectedIndex=-1;owner.ItemsChanged();}
        protected override void RemoveItem(int index){base.RemoveItem(index);if(owner.selected>=Count)owner.SelectedIndex=-1;owner.ItemsChanged();}
        protected override void SetItem(int index,object item){base.SetItem(index,item);owner.ItemsChanged();}
    }
    readonly TextBox input=new FieldTextBox{Visible=false};
    readonly ToolStripDropDown popup=new ToolStripDropDown{AutoSize=false,Padding=new Padding(1),BackColor=Theme.Border,Renderer=new ToolStripProfessionalRenderer(new NightMenuColors())};
    readonly ThemedList choices=new ThemedList{BackColor=Theme.Field,ItemHeight=38};
    readonly ToolStripControlHost host;
    int selected=-1;bool updating;
    public int CornerRadius=Theme.ControlRadius;
    internal int TextOffsetY;
    ComboBoxStyle style=ComboBoxStyle.DropDownList;
    public ItemCollection Items {get;private set;}
    public event EventHandler SelectedIndexChanged;
    public int SelectedIndex {
        get{return selected;}
        set{if(value < -1 || value>=Items.Count)throw new ArgumentOutOfRangeException("value");if(value==selected)return;selected=value;updating=true;try{input.Text=value<0?"":Convert.ToString(Items[value]);}finally{updating=false;}Invalidate();OnTextChanged(EventArgs.Empty);if(SelectedIndexChanged!=null)SelectedIndexChanged(this,EventArgs.Empty);}
    }
    public object SelectedItem {get{return selected<0?null:Items[selected];}set{SelectedIndex=Items.IndexOf(value);}}
    public ComboBoxStyle DropDownStyle {get{return style;}set{style=value;input.Visible=value==ComboBoxStyle.DropDown;TabStop=!input.Visible;PerformLayout();Invalidate();}}
    public override string Text {
        get{return input==null?base.Text:input.Text;}
        set{if(input==null){base.Text=value;return;}int index=Items.IndexOf(value);if(index>=0)SelectedIndex=index;else{SelectedIndex=-1;input.Text=value??"";Invalidate();}}
    }
    internal bool PopupVisible {get{return popup.Visible;}}
    public ThemedSelector(){
        SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw|ControlStyles.Selectable,true);
        Items=new ItemCollection(this);Height=40;Dock=DockStyle.Fill;BackColor=Theme.Field;ForeColor=Theme.Text;Font=MotionPaint.Font("Segoe UI",12);TabStop=true;Cursor=Cursors.Hand;AccessibleRole=AccessibleRole.ComboBox;
        Controls.Add(input);input.Font=choices.Font=Font;
        input.MouseEnter+=(s,e)=>Invalidate();input.MouseLeave+=(s,e)=>Invalidate();
        host=new ToolStripControlHost(choices){AutoSize=false,Margin=Padding.Empty,Padding=Padding.Empty};popup.Items.Add(host);
        popup.Closed+=(sender,args)=>Invalidate();
        choices.MouseClick+=(sender,args)=>{if(args.Button==MouseButtons.Left&&choices.SelectedIndex>=0)Commit();};
        choices.KeyDown+=(sender,args)=>{if(args.KeyCode==Keys.Enter){Commit();args.Handled=true;args.SuppressKeyPress=true;}else if(args.KeyCode==Keys.Escape){popup.Close();FocusInput();args.Handled=true;args.SuppressKeyPress=true;}};
        input.TextChanged+=(sender,args)=>{if(updating)return;int index=Items.IndexOf(input.Text);bool changed=selected!=index;selected=index;Invalidate();OnTextChanged(EventArgs.Empty);if(changed&&SelectedIndexChanged!=null)SelectedIndexChanged(this,EventArgs.Empty);};
        input.KeyDown+=(sender,args)=>{if(args.KeyCode==Keys.F4||(args.Alt&&args.KeyCode==Keys.Down)){ShowChoices();args.Handled=true;args.SuppressKeyPress=true;}};
        input.GotFocus+=(sender,args)=>Invalidate();input.LostFocus+=(sender,args)=>Invalidate();
    }
    void FocusInput(){if(input.Visible)input.Focus();else Focus();}
    void ItemsChanged(){if(popup.Visible)popup.Close();Invalidate();}
    void Commit(){SelectedIndex=choices.SelectedIndex;popup.Close();FocusInput();}
    public void RefreshTheme(){
        // Hosted drop-down controls are outside the form's Controls collection.
        if(popup.IsDisposed)return;
        popup.BackColor=Theme.Border;choices.BackColor=Theme.Field;choices.ForeColor=Theme.Text;
        popup.Invalidate(true);choices.Invalidate(true);
    }
    internal void ShowChoices(){
        if(!Enabled||Items.Count==0)return;if(popup.Visible){popup.Close();return;}
        RefreshTheme();
        choices.Font=Font;choices.Items.Clear();choices.Items.AddRange(Items.ToArray());
        int height=Math.Min(8,Items.Count)*choices.ItemHeight;
        int textWidth=Items.Cast<object>().Max(item=>TextRenderer.MeasureText(Convert.ToString(item),choices.Font,Size.Empty,TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix).Width);
        int width=Math.Min(Screen.FromControl(this).WorkingArea.Width-16,Math.Max(Math.Max(Width,180),textWidth+(int)(48*DeviceDpi/96F)));
        choices.Size=host.Size=new Size(width-2,height);popup.Size=new Size(width,height+2);choices.SelectedIndex=selected;
        popup.Show(this,new Point(0,Height+3));choices.Focus();Invalidate();
    }
    protected override void OnLayout(LayoutEventArgs e){base.OnLayout(e);if(input!=null)NativeInputLayout.Arrange(input,ClientSize,12,40,DeviceDpi);}
    protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(e.Button==MouseButtons.Left){FocusInput();ShowChoices();}}
    protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);Invalidate();}
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);Invalidate();}
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
    protected override bool IsInputKey(Keys key){return key==Keys.Up||key==Keys.Down||key==Keys.Home||key==Keys.End||base.IsInputKey(key);}
    protected override void OnKeyDown(KeyEventArgs e){
        base.OnKeyDown(e);if(e.KeyCode==Keys.F4||e.KeyCode==Keys.Space||(e.Alt&&e.KeyCode==Keys.Down)){ShowChoices();e.Handled=true;}
        else if(Items.Count>0&&(e.KeyCode==Keys.Up||e.KeyCode==Keys.Down||e.KeyCode==Keys.Home||e.KeyCode==Keys.End)){
            SelectedIndex=e.KeyCode==Keys.Home?0:e.KeyCode==Keys.End?Items.Count-1:Math.Max(0,Math.Min(Items.Count-1,selected+(e.KeyCode==Keys.Up?-1:1)));e.Handled=true;
        }
    }
    protected override void OnBackColorChanged(EventArgs e){base.OnBackColorChanged(e);if(input!=null)input.BackColor=BackColor;}
    protected override void OnForeColorChanged(EventArgs e){base.OnForeColorChanged(e);if(input!=null)input.ForeColor=ForeColor;}
    protected override void OnPaint(PaintEventArgs e){
        InputChrome.Draw(e.Graphics,this,CornerRadius,ContainsFocus||popup.Visible,false,!input.Visible);
        float scale=DeviceDpi/96F;
        if(!input.Visible)TextRenderer.DrawText(e.Graphics,Text,Font,
            new Rectangle((int)(12*scale),(int)(TextOffsetY*scale),Math.Max(1,Width-(int)(49*scale)),Height),
            Enabled?ForeColor:Theme.Disabled,TextFormatFlags.Left|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|
            TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis);
        using(var pen=new Pen(!Enabled?Theme.Disabled:popup.Visible?Theme.Focus:Theme.Muted,1.6F*scale)){
            float x=Width-21*scale,y=Height/2F,dy=(popup.Visible?2:-2)*scale;
            e.Graphics.DrawLines(pen,new[]{new PointF(x-4*scale,y+dy),new PointF(x,y-dy),new PointF(x+4*scale,y+dy)});
        }
    }
    protected override void OnFontChanged(EventArgs e){base.OnFontChanged(e);if(input!=null)input.Font=Font;if(choices!=null)choices.Font=Font;PerformLayout();}
    protected override void Dispose(bool disposing){if(disposing)popup.Dispose();base.Dispose(disposing);}
}

// The native edit control keeps editing, undo, selection and clipboard handling.
// Only its scroll chrome is composed here. No timers or window-style rewriting.
sealed class TextViewport : TextBox {
    public event EventHandler ViewChanged;
    public event EventHandler<MouseEventArgs> WheelRequested;
    protected override void WndProc(ref Message message) {
        if(message.Msg==0x20A&&WheelRequested!=null) {
            int delta=(short)(message.WParam.ToInt64()>>16);
            WheelRequested(this,new MouseEventArgs(MouseButtons.None,0,0,0,delta));
            message.Result=IntPtr.Zero;return;
        }
        base.WndProc(ref message);
        switch(message.Msg) {
            case 0x115: case 0x20A: case 0xB6: case 0xB7: // scroll / wheel / line scroll / caret
            case 0x100: case 0x102: case 0x202:          // keyboard / typing / selection
                if(ViewChanged!=null)ViewChanged(this,EventArgs.Empty);
                break;
        }
    }
}

sealed class ThemedEditor : UserControl {
    public bool BorderVisible {get;set;}
    readonly TextViewport input=new TextViewport {
        Multiline=true,WordWrap=true,ScrollBars=ScrollBars.None,BorderStyle=BorderStyle.None,
        Dock=DockStyle.Fill,BackColor=Theme.Field,ForeColor=Theme.Text,MaxLength=0,
        AcceptsReturn=true,HideSelection=false
    };
    readonly SlimScrollBar bar=new SlimScrollBar { Dock=DockStyle.Right,LineUnits=true };
    readonly Panel track=new Panel { Dock=DockStyle.Right,Width=12 };
    bool synchronizing;
    [DllImport("user32.dll")]static extern IntPtr SendMessage(IntPtr window,int message,IntPtr wParam,IntPtr lParam);
    internal TextBox Input { get { return input; } }
    internal SlimScrollBar ScrollBar { get { return bar; } }
    public override string Text { get { return input==null?base.Text:input.Text; } set { if(input==null)base.Text=value;else input.Text=value??""; } }
    public bool ReadOnly { get { return input.ReadOnly; } set { input.ReadOnly=value; } }
    public bool AcceptsTab { get { return input.AcceptsTab; } set { input.AcceptsTab=value; } }
    public int TextLength { get { return input.TextLength; } }
    public int SelectionStart { get { return input.SelectionStart; } set { input.SelectionStart=value; } }
    public string[] Lines { get { return input.Lines; } set { input.Lines=value; } }
    protected override CreateParams CreateParams { get { var cp=base.CreateParams;cp.Style|=0x02000000;return cp; } }
    public ThemedEditor(string value="") {
        SetStyle(ControlStyles.AllPaintingInWmPaint|ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
        BorderVisible=true;Dock=DockStyle.Fill;Height=100;BackColor=Theme.Field;ForeColor=Theme.Text;Padding=new Padding(12);
        Font=MotionPaint.Font("Segoe UI",12);input.Font=Font;
        input.MouseEnter+=(s,e)=>{if(!ContainsFocus&&!input.ReadOnly)Invalidate();};
        input.MouseLeave+=(s,e)=>{if(!ContainsFocus&&!input.ReadOnly)Invalidate();};
        bar.Dock=DockStyle.Fill;track.Controls.Add(bar);Controls.Add(input);Controls.Add(track);
        input.TextChanged+=(sender,args)=>{OnTextChanged(EventArgs.Empty);UpdateViewport();};
        input.GotFocus+=(sender,args)=>Invalidate();input.LostFocus+=(sender,args)=>Invalidate();
        input.ViewChanged+=(sender,args)=>UpdateViewport();
        input.WheelRequested+=(sender,args)=>bar.ScrollWheel(args.Delta);
        input.HandleCreated+=(sender,args)=>UpdateViewport();
        input.Resize+=(sender,args)=>UpdateViewport();
        bar.ValueChanged+=(sender,args)=>ScrollToLine(bar.Value);
        Text=value;
    }
    int FirstLine { get { return input.IsHandleCreated?SendMessage(input.Handle,0xCE,IntPtr.Zero,IntPtr.Zero).ToInt32():0; } }
    void ScrollToLine(int line) {
        if(synchronizing||!input.IsHandleCreated)return;
        SendMessage(input.Handle,0xB6,IntPtr.Zero,new IntPtr(line-FirstLine));
        UpdateViewport();
    }
    void UpdateViewport() {
        if(synchronizing||!input.IsHandleCreated)return;
        synchronizing=true;
        try {
            int count=SendMessage(input.Handle,0xBA,IntPtr.Zero,IntPtr.Zero).ToInt32();
            int visible=Math.Max(1,input.ClientSize.Height/Math.Max(1,input.Font.Height));
            bar.SetRange(count,visible);bar.Value=FirstLine;bar.Visible=count>visible;
        } finally { synchronizing=false; }
    }
    public void AppendText(string text) { input.AppendText(text);UpdateViewport(); }
    public void Clear() { input.Clear(); }
    public void ScrollToCaret() { input.ScrollToCaret();UpdateViewport(); }
    public new bool Focus() { return input.Focus(); }
    protected override void OnPaint(PaintEventArgs e){base.OnPaint(e);if(BorderVisible)InputChrome.Draw(e.Graphics,this,4,ContainsFocus);}
    protected override void OnEnter(EventArgs e) { base.OnEnter(e);input.Focus(); }
    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e);if(input!=null){input.Font=Font;UpdateViewport();} }
    protected override void OnBackColorChanged(EventArgs e) { base.OnBackColorChanged(e);if(input!=null)input.BackColor=BackColor;if(bar!=null)bar.BackColor=BackColor;if(track!=null)track.BackColor=BackColor; }
    protected override void OnForeColorChanged(EventArgs e) { base.OnForeColorChanged(e);if(input!=null)input.ForeColor=ForeColor; }
}

class ThemedList : UserControl {
    float logicalScale=1F;
    int hoverIndex=-1;
    ToolTip rowTip;
    protected int HoverIndex {get{return hoverIndex;}}
    protected virtual float RowScale {get{return Math.Max(DeviceDpi/96F,logicalScale);}}
    protected override void ScaleControl(SizeF factor,BoundsSpecified specified){
        logicalScale*=factor.Height;
        base.ScaleControl(factor,specified);
        UpdateRange();
    }
    protected override void OnDpiChangedAfterParent(EventArgs e){
        base.OnDpiChangedAfterParent(e);UpdateRange();EnsureSelectionVisible();
    }
    public sealed class ItemCollection : Collection<object> {
        readonly ThemedList owner;
        internal ItemCollection(ThemedList owner) { this.owner=owner; }
        public void AddRange(object[] values) { owner.BeginUpdate();try{foreach(object value in values)Add(value);}finally{owner.EndUpdate();} }
        protected override void InsertItem(int index,object value) { base.InsertItem(index,value);owner.ItemsChanged(); }
        protected override void ClearItems() { base.ClearItems();owner.ItemsChanged(); }
        protected override void RemoveItem(int index) { base.RemoveItem(index);owner.ItemsChanged(); }
        protected override void SetItem(int index,object value) { base.SetItem(index,value);owner.ItemsChanged(); }
    }
    readonly SlimScrollBar bar=new SlimScrollBar { Dock=DockStyle.Right };
    readonly SelectionMotion selectionMotion=new SelectionMotion();
    protected float SelectionAmount{get{return selectionMotion.Amount(this);}}
    int selected=-1,itemHeight=44,updateDepth;bool rangeDirty,selectionDirty;string lastTip;
    internal bool Scrollable{get{return bar.Maximum>0;}}
    void InvalidateRow(int index){
        if(index<0||index>=Items.Count)return;
        int top=HeaderHeight+index*ItemHeight-bar.Value;
        if(top+ItemHeight<=HeaderHeight||top>=Height)return;
        Invalidate(new Rectangle(0,top,ContentWidth,ItemHeight));
    }
    public void BeginUpdate(){updateDepth++;}
    public void EndUpdate(){if(updateDepth==0)throw new InvalidOperationException("BeginUpdate is required.");if(--updateDepth!=0)return;bool changed=selectionDirty;selectionDirty=false;if(rangeDirty){rangeDirty=false;UpdateRange();}EnsureSelectionVisible();Invalidate();if(changed&&SelectedIndexChanged!=null)SelectedIndexChanged(this,EventArgs.Empty);}
    void SelectionChanged(int previous=-1,bool full=true){
        if(updateDepth>0){selectionDirty=true;return;}
        int before=bar.Value;
        EnsureSelectionVisible();
        if(bar.Value==before){if(full)Invalidate();else{InvalidateRow(previous);InvalidateRow(selected);}}
        if(SelectedIndexChanged!=null)SelectedIndexChanged(this,EventArgs.Empty);
    }
    void EnsureSelectionVisible(){if(selected<0)return;int top=selected*ItemHeight;if(top<bar.Value)bar.Value=top;if(top+ItemHeight>bar.Value+Height-HeaderHeight)bar.Value=top+ItemHeight-(Height-HeaderHeight);}
    public ItemCollection Items { get;private set; }
    public event EventHandler SelectedIndexChanged;
    public int ItemHeight { get { return Math.Max(1,(int)Math.Round(itemHeight*RowScale)); } set { itemHeight=Math.Max(20,value);UpdateRange(); } }
    protected int ContentOffset { get { return bar.Value; } }
    protected virtual int HeaderHeight { get { return 0; } }
    protected int ContentWidth { get { return Math.Max(1,ClientSize.Width-(bar.Maximum>0?bar.Width:0)); } }
    public object SelectedItem { get { return selected<0?null:Items[selected]; } }
    public int SelectedIndex {
        get { return selected; }
        set {
            if(value< -1||value>=Items.Count)throw new ArgumentOutOfRangeException("value");
            if(value==selected)return;
            int previous=selected;selected=value;
            bool animate=AnimateSelection&&updateDepth==0&&Focused&&value>=0;
            selectionMotion.Start(this,this,animate);
            SelectionChanged(previous,animate);
        }
    }
    protected virtual bool AnimateSelection {get{return true;}}
    public ThemedList() {
        Items=new ItemCollection(this);Dock=DockStyle.Fill;BackColor=Theme.Bg;ForeColor=Theme.Text;TabStop=true;
        AccessibleRole=AccessibleRole.List;
        SetStyle(ControlStyles.AllPaintingInWmPaint|ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
        Controls.Add(bar);bar.BackColor=BackColor;
        bar.ValueChanged+=(sender,args)=>{SetHover(-1);Invalidate();};
    }
    void ItemsChanged() {
        SetHover(-1);bool cleared=selected>=Items.Count;if(cleared)selected=-1;
        UpdateRange();if(cleared)SelectionChanged();
    }
    void UpdateRange() { if(updateDepth>0){rangeDirty=true;return;}if(bar==null||Items==null)return;bar.SetRange(Items.Count*ItemHeight,Math.Max(0,Height-HeaderHeight));bar.Visible=bar.Maximum>0;Invalidate(); }
    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e);UpdateRange();if(selected>=0&&Height>HeaderHeight){int top=selected*ItemHeight;if(top<bar.Value)bar.Value=top;else if(top+ItemHeight>bar.Value+Height-HeaderHeight)bar.Value=Math.Max(0,top+ItemHeight-(Height-HeaderHeight));} }
    protected override void OnBackColorChanged(EventArgs e) { base.OnBackColorChanged(e);if(bar!=null)bar.BackColor=BackColor; }
    protected override void OnPaint(PaintEventArgs e) {
        e.Graphics.Clear(BackColor);DrawHeader(e.Graphics);
        int first=bar.Value/ItemHeight;
        var saved=e.Graphics.Save();e.Graphics.SetClip(new Rectangle(0,HeaderHeight,ContentWidth,Math.Max(0,Height-HeaderHeight)));
        for(int index=first;index<Items.Count;index++) {
            int top=HeaderHeight+index*ItemHeight-bar.Value;if(top>=Height)break;
            DrawItem(e.Graphics,index,new Rectangle(0,top,ContentWidth,ItemHeight),index==selected);
        }
        e.Graphics.Restore(saved);
    }
    protected virtual void DrawHeader(Graphics graphics) { }
    protected void DrawSelection(Graphics graphics,int index,Rectangle bounds,bool active) {
        var fill=active?Theme.Selected:Enabled&&index==hoverIndex?Theme.Hover:BackColor;
        using(var brush=new SolidBrush(fill))graphics.FillRectangle(brush,bounds);
        if(!active)return;
        using(var brush=new SolidBrush(MotionPaint.Mix(fill,Theme.HighContrast?Theme.OnSelected:Theme.Focus,SelectionAmount)))
            graphics.FillRectangle(brush,bounds.Left,bounds.Top,Math.Max(2,(int)(3*RowScale)),bounds.Height);
        if(ContainsFocus&&ShowFocusCues&&bounds.Width>8)
            ControlPaint.DrawFocusRectangle(graphics,Rectangle.Inflate(bounds,-3,-3),Theme.OnSelected,Theme.Selected);
    }
    protected virtual void DrawItem(Graphics graphics,int index,Rectangle bounds,bool active) {
        DrawSelection(graphics,index,bounds,active);
        int indent=(int)(13*RowScale);
        TextRenderer.DrawText(graphics,Convert.ToString(Items[index]),Font,
            new Rectangle(bounds.Left+indent,bounds.Top,Math.Max(1,bounds.Width-2*indent),bounds.Height),
            !Enabled?Theme.Disabled:active?Theme.OnSelected:ForeColor,
            TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|
            TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine|TextFormatFlags.PreserveGraphicsClipping);
    }
    protected virtual string RowHint(int index){
        string value=Convert.ToString(Items[index]);
        return TextRenderer.MeasureText(value,Font,Size.Empty,TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix).Width>ContentWidth-26*RowScale?value:null;
    }
    void SetHover(int index){
        if(hoverIndex==index)return;
        int previous=hoverIndex;
        hoverIndex=index;
        string tip=index<0?null:RowHint(index);
        if(tip!=lastTip){
            lastTip=tip;
            if(rowTip==null&&!String.IsNullOrEmpty(tip))rowTip=Theme.ToolTip();
            if(rowTip!=null)rowTip.SetToolTip(this,tip);
        }
        InvalidateRow(previous);
        InvalidateRow(index);
    }
    protected override void OnMouseMove(MouseEventArgs e){
        base.OnMouseMove(e);
        int row=e.Y<HeaderHeight?-1:(e.Y-HeaderHeight+bar.Value)/ItemHeight;
        SetHover(row<Items.Count?row:-1);
    }
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);if(IsHandleCreated&&ClientRectangle.Contains(PointToClient(Cursor.Position)))return;SetHover(-1);}
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);InvalidateRow(selected);}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);InvalidateRow(selected);}
    protected override void Dispose(bool disposing){
        if(disposing&&rowTip!=null){rowTip.Dispose();rowTip=null;}
        base.Dispose(disposing);
    }
    protected override void OnMouseDown(MouseEventArgs e) {
        base.OnMouseDown(e);if(e.Button!=MouseButtons.Left||e.Y<HeaderHeight)return;
        if(!Focused)Focus();
        int index=(e.Y-HeaderHeight+bar.Value)/ItemHeight;if(index>=0&&index<Items.Count)SelectedIndex=index;
    }
    protected override void OnMouseWheel(MouseEventArgs e) { bar.ScrollWheel(e.Delta);base.OnMouseWheel(e); }
    protected override bool IsInputKey(Keys keyData) { return new[]{Keys.Up,Keys.Down,Keys.Home,Keys.End,Keys.PageUp,Keys.PageDown}.Contains(keyData&Keys.KeyCode)||base.IsInputKey(keyData); }
    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);if(Items.Count==0)return;int target=selected;
        switch(e.KeyCode){case Keys.Up:target--;break;case Keys.Down:target++;break;case Keys.Home:target=0;break;case Keys.End:target=Items.Count-1;break;case Keys.PageUp:target-=Math.Max(1,(Height-HeaderHeight)/ItemHeight);break;case Keys.PageDown:target+=Math.Max(1,(Height-HeaderHeight)/ItemHeight);break;default:return;}
        SelectedIndex=Math.Max(0,Math.Min(Items.Count-1,target));e.Handled=true;
    }
}

sealed class AdapterRow {
    public readonly string[] Cells;
    public AdapterRow(string[] cells) { Cells=cells; }
}
sealed class AdapterList : ThemedList {
    public event EventHandler ConfigureRequested{add{DoubleClick+=value;}remove{DoubleClick-=value;}}
    static readonly string[] Columns={"ID","Подключение","Модель","MAC","Подсеть / узел"};
    protected override int HeaderHeight{get{return (int)Math.Round(40*RowScale);}}
    internal int RowsHeight{get{return HeaderHeight+Math.Max(1,Items.Count)*ItemHeight;}}
    protected override bool AnimateSelection {get{return false;}}
    // Draw the opaque table in a single buffer, including the header and empty area.
    public AdapterList(){
        SetStyle(ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.Opaque,true);
        ItemHeight=48;Font=UiTypography.Make(10);AccessibleName="Сетевые адаптеры";}

    protected override string RowHint(int index){
        var row=(AdapterRow)Items[index];
        return String.Join(Environment.NewLine,Columns.Select((title,i)=>title+"  "+row.Cells[i]));
    }
    protected override void DrawHeader(Graphics graphics){
        var bounds=new Rectangle(0,0,ContentWidth,HeaderHeight);
        using(var brush=new SolidBrush(Theme.Panel))graphics.FillRectangle(brush,bounds);
        DrawCells(graphics,Columns,bounds,true,false);
        using(var pen=new Pen(Theme.Line))graphics.DrawLine(pen,0,HeaderHeight-1,ContentWidth,HeaderHeight-1);
        if(Items.Count==0)using(var font=UiTypography.Gdi(10*RowScale))
            TextRenderer.DrawText(graphics,"Нет сетевых адаптеров",font,new Rectangle(0,HeaderHeight,ContentWidth,ItemHeight),Theme.Muted,
                TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis);
    }
    protected override void DrawItem(Graphics graphics,int index,Rectangle bounds,bool active){
        DrawSelection(graphics,index,bounds,active);
        DrawCells(graphics,((AdapterRow)Items[index]).Cells,bounds,false,active);
        using(var pen=new Pen(Theme.Line))graphics.DrawLine(pen,bounds.Left,bounds.Bottom-1,bounds.Right,bounds.Bottom-1);
    }

    // One shared grid for the header and all rows. At narrow widths pair related
    // values vertically, leaving the full centre column to the model and MAC.
    void DrawCells(Graphics graphics,string[] cells,Rectangle bounds,bool header,bool active){
        float scale=RowScale;
        int width=bounds.Width;
        bool compact=width<520*scale;
        int pad=(int)((width<600*scale?6:9)*scale);
        var ink=!Enabled?Theme.Disabled:active?Theme.OnSelected:header?Theme.Muted:Theme.Text;
        const TextFormatFlags flags=TextFormatFlags.NoPadding|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|
            TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.PreserveGraphicsClipping;
        using(var font=UiTypography.Gdi((header?9:10.5F)*scale,header?500:400)){
            Action<int,int,int,int,int> cell=(index,x,y,w,h)=>{
                if(w<=2*pad)return;
                string value=header&&compact&&index==1?"Режим":header&&compact&&index==4?"Подсеть":cells[index];
                var box=new Rectangle(bounds.Left+x+pad,bounds.Top+y,w-2*pad,h);
                TextRenderer.DrawText(graphics,value,font,box,ink,flags);
            };
            int height=bounds.Height;
            if(compact){
                int middle=Math.Min(width,Math.Max((int)(151*scale),width*40/100));
                int left=Math.Min(Math.Max(0,width-middle),Math.Max((int)(84*scale),(width-middle)*45/100)),half=height/2;
                cell(0,0,0,left,half);cell(1,0,half,left,height-half);
                cell(2,left,0,middle,half);cell(3,left,half,middle,height-half);
                cell(4,left+middle,0,width-left-middle,height);
            }else{
                int id=width*12/100,mode=Math.Max((int)(98*scale),width*16/100);
                int mac=Math.Max((int)(150*scale),width*23/100);
                int model=(width-id-mode-mac)/2;
                cell(0,0,0,id,height);cell(1,id,0,mode,height);cell(2,id+mode,0,model,height);
                cell(3,id+mode+model,0,mac,height);cell(4,id+mode+model+mac,0,width-id-mode-model-mac,height);
            }
        }
    }
}

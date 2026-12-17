using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

sealed class WorkspaceSplit : SplitContainer {
    Func<int> defaultWidth;
    int minimumUserWidth, maximumUserWidth;
    float scale = 1F;
    bool applying, scaling, committingDrag;
    internal int PreferredWidth { get; private set; }

    public WorkspaceSplit() {
        FixedPanel = FixedPanel.Panel1;
        SplitterMoving += (sender, args) => {
            int min, max;
            if (!TryRange(out min, out max) || args.SplitX < min || args.SplitX > max) args.Cancel = true;
        };
        SplitterMoved += (sender, args) => {
            if (committingDrag && !applying) RememberWidth();
        };
    }

    internal void ConfigureWidth(Func<int> width, int preferred = 0, int minimum = 0, int maximum = 0) {
        defaultWidth = width;
        PreferredWidth = preferred;
        minimumUserWidth = minimum;
        maximumUserWidth = maximum;
        ApplyWidth();
    }

    int Pixels(int width) { return (int)Math.Round(width * scale); }

    bool TryRange(out int min, out int max) {
        min = Panel1MinSize;
        max = ClientSize.Width - Panel2MinSize - SplitterWidth;
        if (max < min || Panel1Collapsed || Panel2Collapsed) return false;
        if (maximumUserWidth > 0) max = Math.Max(min, Math.Min(max, Pixels(maximumUserWidth)));
        return true;
    }

    void ApplyWidth() {
        int min, max;
        if (defaultWidth == null || applying || scaling || committingDrag || !TryRange(out min, out max)) return;
        int logicalWidth = PreferredWidth > 0 ? PreferredWidth : defaultWidth();
        if (maximumUserWidth > 0) logicalWidth = Math.Min(logicalWidth, maximumUserWidth);
        SetDistance(Math.Max(min, Math.Min(max, Pixels(logicalWidth))));
    }

    void SetDistance(int distance) {
        if (SplitterDistance == distance) return;
        applying = true;
        try { SplitterDistance = distance; }
        finally { applying = false; }
    }

    void RememberWidth() { PreferredWidth = (int)Math.Round(SplitterDistance / scale); }

    protected override void OnSizeChanged(EventArgs args) {
        base.OnSizeChanged(args);
        ApplyWidth();
    }

    protected override void ScaleControl(SizeF factor, BoundsSpecified specified) {
        if ((specified & BoundsSpecified.Width) != 0) scale *= factor.Width;
        scaling = true;
        try { base.ScaleControl(factor, specified); }
        finally { scaling = false; }
        ApplyWidth();
    }

    protected override void OnKeyDown(KeyEventArgs args) {
        if (defaultWidth == null || args.KeyCode != Keys.Left && args.KeyCode != Keys.Right) {
            base.OnKeyDown(args);
            return;
        }
        args.Handled = true;
        args.SuppressKeyPress = true;
        int min, max;
        if (!TryRange(out min, out max)) return;
        int step = Pixels(16) * (args.KeyCode == Keys.Left ? -1 : 1);
        int userMin = Math.Min(max, Math.Max(min, Pixels(minimumUserWidth)));
        int position = Math.Max(userMin, Math.Min(max, SplitterDistance + step));
        if (position == SplitterDistance) return;
        SetDistance(position);
        RememberWidth();
    }

    protected override void WndProc(ref Message message) {
        // WinForms commits a native drag inside WM_LBUTTONUP; layout moves
        // also raise SplitterMoved and must not replace the preference.
        if (message.Msg != 0x0202 || IsSplitterFixed) {
            base.WndProc(ref message);
            return;
        }
        committingDrag = true;
        try { base.WndProc(ref message); }
        finally { committingDrag = false; }
    }
}

// The scrollbar owns scroll position; the viewport owns measurement and clipping.
// Neither component creates native scrollbars or changes Windows window styles.
sealed class SlimScrollBar : Control {
    int contentLength, viewportLength, position, grabOffset;
    bool dragging, hover;
    public event EventHandler ValueChanged;
    public bool LineUnits { get;set; }
    public int Maximum { get { return Math.Max(0,contentLength-viewportLength); } }
    public int Value {
        get { return position; }
        set {
            int next=Math.Max(0,Math.Min(Maximum,value));
            if(next==position) return;
            position=next;
            Invalidate();
            if(ValueChanged!=null) ValueChanged(this,EventArgs.Empty);
        }
    }
    public SlimScrollBar() {
        Width=12; TabStop=true; BackColor=Theme.Panel;
        AccessibleRole=AccessibleRole.ScrollBar; AccessibleName="Прокрутка списка";
        SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
    }
    public void SetRange(int content,int viewport) {
        contentLength=Math.Max(0,content); viewportLength=Math.Max(0,viewport);
        Value=position; Invalidate();
    }
    int TrackInset { get { return Math.Max(2,Width/3); } }
    internal Rectangle Thumb {
        get {
            int inset=TrackInset,track=Math.Max(1,ClientSize.Height-inset*2);
            int length=Maximum==0?track:Math.Min(track,Math.Max(7*inset,(int)((long)track*viewportLength/Math.Max(1,contentLength))));
            int top=inset+(Maximum==0?0:(int)((long)(track-length)*Value/Maximum));
            int thickness=Math.Max(3,hover||dragging?Width/2:inset);
            return new Rectangle((Width-thickness)/2,top,thickness,length);
        }
    }
    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);
        if(Maximum==0) return;
        var thumb=Thumb;
        int x=thumb.Left+thumb.Width/2,cap=Math.Min(thumb.Width/2,thumb.Height/2);
        using(var pen=new Pen(!Enabled?Theme.Disabled:dragging?Theme.Focus:hover?Theme.Link:Theme.Border,thumb.Width)) {
            pen.StartCap=pen.EndCap=LineCap.Round;
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            e.Graphics.DrawLine(pen,x,thumb.Top+cap,x,thumb.Bottom-cap);
        }
        if(Focused&&ShowFocusCues&&Width>2)ControlPaint.DrawFocusRectangle(e.Graphics,new Rectangle(1,thumb.Top,Width-2,thumb.Height),Theme.Focus,BackColor);
    }
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
    protected override bool IsInputKey(Keys keyData) {
        return new[]{Keys.Up,Keys.Down,Keys.PageUp,Keys.PageDown,Keys.Home,Keys.End}.Contains(keyData&Keys.KeyCode)||base.IsInputKey(keyData);
    }
    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        switch(e.KeyCode) {
            case Keys.Up:Value-=LineUnits?1:32;break;case Keys.Down:Value+=LineUnits?1:32;break;
            case Keys.PageUp:Value-=viewportLength;break;case Keys.PageDown:Value+=viewportLength;break;
            case Keys.Home:Value=0;break;case Keys.End:Value=Maximum;break;default:return;
        }
        e.Handled=true;
    }
    protected override void OnMouseEnter(EventArgs e) { hover=true;Invalidate();base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover=false;Invalidate();base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) {
        base.OnMouseDown(e);
        if(e.Button!=MouseButtons.Left) return;
        Focus(); var thumb=Thumb;
        if(e.Y>=thumb.Top&&e.Y<=thumb.Bottom) { dragging=true;grabOffset=e.Y-thumb.Top;Capture=true;Invalidate(); }
        else Value+=e.Y<thumb.Top?-viewportLength:viewportLength;
    }
    protected override void OnMouseMove(MouseEventArgs e) {
        base.OnMouseMove(e);
        if(dragging) {
            int travel=ClientSize.Height-TrackInset*2-Thumb.Height;
            if(travel>0) Value=(int)((long)(e.Y-grabOffset-TrackInset)*Maximum/travel);
        }
    }
    protected override void OnMouseUp(MouseEventArgs e) { dragging=false;Capture=false;Invalidate();base.OnMouseUp(e); }
    protected override void OnMouseCaptureChanged(EventArgs e) { dragging=false;Invalidate();base.OnMouseCaptureChanged(e); }
    protected override void OnMouseWheel(MouseEventArgs e) {
        base.OnMouseWheel(e);ScrollWheel(e.Delta);
    }
    internal void ScrollWheel(int delta) {
        int lines=SystemInformation.MouseWheelScrollLines;
        int pixels=lines<0?viewportLength:lines*(LineUnits?1:Font.Height);
        Value-=delta*pixels/SystemInformation.MouseWheelScrollDelta;
    }
}

sealed class ScrollSurface : BufferedPanel, IMessageFilter {
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    public bool PreFilterMessage(ref Message message){
        if(message.Msg!=0x020A||!Visible||!bar.Visible)return false;
        Control target=Control.FromHandle(WindowFromPoint(Cursor.Position))??Control.FromHandle(message.HWnd);
        for(Control current=target;current!=null;current=current.Parent){
            if(current is ScrollSurface&&((ScrollSurface)current).ScrollBar.Visible){if(current!=this)return false;Wheel(this,new HandledMouseEventArgs(MouseButtons.None,0,0,0,unchecked((short)((long)message.WParam>>16))));return true;}
            if(current is TextBoxBase||(current is ThemedList&&((ThemedList)current).Scrollable))return false;
        }return false;
    }
    protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);Application.AddMessageFilter(this);}
    protected override void OnHandleDestroyed(EventArgs e){Application.RemoveMessageFilter(this);base.OnHandleDestroyed(e);}
    readonly Panel viewport=new BufferedPanel { Dock=DockStyle.Fill };
    readonly SlimScrollBar bar=new SlimScrollBar { Dock=DockStyle.Right };
    readonly Control content;
    bool arranging;
    public int ScrollOffset { get { return bar.Value; } set { bar.Value=value; } }
    internal SlimScrollBar ScrollBar { get { return bar; } }
    internal void SetVirtualRange(int total,int offset){bar.SetRange(total,Math.Max(0,ClientSize.Height-Padding.Vertical));bar.Value=offset;bar.Visible=bar.Maximum>0;}
    // Some tables with a spanning FlowLayoutPanel overestimate the last row
    // in GetPreferredSize. Opt in only when all rows lay out at height 1.
    internal bool MeasureChildBounds { get; set; }
    public ScrollSurface(Control content) {
        this.content=content; AutoScroll=false; Dock=DockStyle.Fill;
        content.Dock=DockStyle.None; viewport.Controls.Add(content);
        Controls.Add(viewport); Controls.Add(bar);
        bar.ValueChanged+=(sender,args)=>{var virtualContent=content as IVirtualScrollContent;if(virtualContent!=null&&virtualContent.VirtualMode)virtualContent.SetViewport(content.Width,content.Height,bar.Value);else content.Top=-bar.Value;};
        content.SizeChanged+=(sender,args)=>PerformLayout();
        content.ControlAdded+=(sender,args)=>PerformLayout();
        content.ControlRemoved+=(sender,args)=>PerformLayout();
        viewport.MouseWheel+=Wheel; content.MouseWheel+=Wheel;
    }
    void Wheel(object sender,MouseEventArgs e) {
        bar.ScrollWheel(e.Delta);
        var handled=e as HandledMouseEventArgs;if(handled!=null)handled.Handled=true;
    }
    protected override void OnMouseWheel(MouseEventArgs e) { Wheel(this,e);base.OnMouseWheel(e); }
    protected override void OnBackColorChanged(EventArgs e) {
        base.OnBackColorChanged(e);
        if(viewport!=null)viewport.BackColor=BackColor;
        if(bar!=null)bar.BackColor=BackColor;
    }
    protected override void OnLayout(LayoutEventArgs e) {
        if(content==null) { base.OnLayout(e);return; }
        if(arranging) return;
        arranging=true;
        try {
            int width=Math.Max(1,ClientSize.Width-Padding.Horizontal-bar.Width);
            var virtualContent=content as IVirtualScrollContent;
            if(virtualContent!=null&&virtualContent.VirtualMode){int viewportHeight=Math.Max(1,ClientSize.Height-Padding.Vertical),total=virtualContent.ContentHeight(width);content.MinimumSize=Size.Empty;content.MaximumSize=Size.Empty;content.SetBounds(0,0,width,viewportHeight);bar.SetRange(total,viewportHeight);bar.Visible=bar.Maximum>0;base.OnLayout(e);virtualContent.SetViewport(width,viewportHeight,bar.Value);return;}
            content.MinimumSize=new Size(width,0); content.MaximumSize=new Size(width,0);
            content.Width=width;
            // Measure from an unconstrained height; a previously stretched table
            // must not hide rows below its old viewport height.
            content.Height=1;content.PerformLayout();
            int children=content.Controls.Cast<Control>().Where(c=>c.Visible).Select(c=>c.Bottom+c.Margin.Bottom).DefaultIfEmpty(0).Max()+content.Padding.Bottom;
            // Theme.Fields uses only auto-sized rows. GetPreferredSize may
            // include space for a hidden block (e.g. DHCP reservations).
            var fields=content as TableLayoutPanel;
            bool measured=fields!=null&&fields.Tag is int&&children>content.Padding.Bottom&&
                fields.RowStyles.Cast<RowStyle>().All(row=>row.SizeType==SizeType.AutoSize);
            int height=measured||(MeasureChildBounds&&children>content.Padding.Bottom)?children:Math.Max(children,content.GetPreferredSize(new Size(width,0)).Height);
            content.Height=height;
            bar.SetRange(height,Math.Max(0,ClientSize.Height-Padding.Vertical));
            bar.Visible=bar.Maximum>0;
            base.OnLayout(e);
            content.Location=new Point(0,-bar.Value);
        } finally { arranging=false; }
    }
}

sealed class MachineIcon : PictureBox {
    protected override void OnPaint(PaintEventArgs e){base.OnPaint(e);if(Image!=null)return;e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;int size=Math.Min(Width,Height)-4;var screen=new Rectangle((Width-size)/2,(Height-size)/2,size,Math.Max(8,size*2/3));using(var pen=new Pen(Theme.Accent,1.7F)){e.Graphics.DrawRectangle(pen,screen);int middle=screen.Left+screen.Width/2;e.Graphics.DrawLine(pen,middle,screen.Bottom,middle,screen.Bottom+5);e.Graphics.DrawLine(pen,middle-6,screen.Bottom+6,middle+6,screen.Bottom+6);}}
}

interface IToolVisibility {void SetHostVisible(bool visible);}
interface IToolNavigationGuard {bool CanDeactivate{get;}}
sealed class EmbeddedToolPage : BufferedPanel {
    readonly Func<string,Control> create;Control child,previous;Form owner;string machine,previousMachine;public Control Tool{get{return child;}}
    public event Action<Control> ToolReady;
    public EmbeddedToolPage(Func<string,Control> create){this.create=create;VisibleChanged+=(s,e)=>{EnsureTool();UpdateVisibility(s,e);};}
    void UpdateVisibility(object sender,EventArgs args){Notify(child,Visible&&(owner==null||owner.WindowState!=FormWindowState.Minimized));}
    static void Notify(Control control,bool visible){var lifetime=control as IToolVisibility;if(lifetime!=null)lifetime.SetHostVisible(visible);}
    internal bool CanSelectMachine(string name){var guard=child as IToolNavigationGuard;return machine==name||guard==null||guard.CanDeactivate;}
    public void SelectMachine(string name){if(machine==name||!CanSelectMachine(name))return;Notify(child,false);if(child!=null)child.Visible=false;if(name==previousMachine){var old=child;child=previous;previous=old;previousMachine=machine;}else{if(previous!=null)previous.Dispose();previous=child;previousMachine=machine;child=null;}machine=name;EnsureTool();}
    void EnsureTool(){if(!Visible||!IsHandleCreated||String.IsNullOrEmpty(machine))return;if(child==null){child=create(machine);var form=child as Form;if(form!=null){form.TopLevel=false;form.FormBorderStyle=FormBorderStyle.None;}child.MinimumSize=Size.Empty;child.Dock=DockStyle.Fill;Controls.Add(child);}child.Show();child.BringToFront();UpdateVisibility(this,EventArgs.Empty);if(ToolReady!=null)ToolReady(child);}
    void ReleaseTool(){Notify(child,false);Notify(previous,false);if(child!=null)child.Dispose();if(previous!=null)previous.Dispose();child=previous=null;}
    protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);owner=FindForm();if(owner!=null){owner.Resize+=UpdateVisibility;owner.VisibleChanged+=UpdateVisibility;}EnsureTool();}
    protected override void OnHandleDestroyed(EventArgs e){if(owner!=null){owner.Resize-=UpdateVisibility;owner.VisibleChanged-=UpdateVisibility;owner=null;}base.OnHandleDestroyed(e);}
    protected override void Dispose(bool disposing){if(disposing){if(owner!=null){owner.Resize-=UpdateVisibility;owner.VisibleChanged-=UpdateVisibility;owner=null;}ReleaseTool();}base.Dispose(disposing);}
}

sealed class InspectorWorkspace : BufferedPanel {
    float scale=1F;bool arranging;protected override void ScaleControl(SizeF factor,BoundsSpecified specified){scale*=factor.Width;base.ScaleControl(factor,specified);}
    readonly Control body,inspector,actions;
    public InspectorWorkspace(Control body,Control inspector,Control actions=null){this.body=body;this.inspector=inspector;this.actions=actions;BackColor=Theme.Bg;Controls.Add(body);if(inspector!=null)Controls.Add(inspector);if(actions!=null){Controls.Add(actions);actions.VisibleChanged+=(s,e)=>PerformLayout();actions.SizeChanged+=(s,e)=>PerformLayout();}}
    protected override void OnLayout(LayoutEventArgs e){
        base.OnLayout(e);if(body==null||arranging)return;arranging=true;
        try{if(inspector==null){int footer=actions!=null&&actions.Visible?actions.GetPreferredSize(new Size(Math.Max(1,Width),0)).Height:0;body.SetBounds(0,0,Math.Max(1,Width),Math.Max(1,Height-footer));if(actions!=null)actions.SetBounds(0,Math.Max(0,Height-footer),Math.Max(1,Width),footer);return;}bool wide=ClientSize.Width>=740*scale;int gap=(int)(16*scale),side=wide?(int)(220*scale):Width;
            int ah=actions!=null&&actions.Visible?actions.GetPreferredSize(new Size(side,0)).Height:0;var card=inspector as ConfigurationInspector;
            if(wide){body.SetBounds(0,0,Math.Max(1,Width-side-gap),Height);int h=Math.Min(Math.Max(1,Height-(ah>0?ah+gap:0)),card==null?Height:card.CardHeight);int y=Math.Max(0,Math.Min((Height-h)/2,Height-h-(ah>0?ah+gap:0)));inspector.SetBounds(Width-side,y,side,h);if(actions!=null)actions.SetBounds(Width-side,y+h+gap,side,ah);}
            else{int h=Math.Min((int)(180*scale),Height/3);int reserved=h+(ah>0?ah+gap:0);body.SetBounds(0,0,Width,Math.Max(1,Height-reserved-gap));inspector.SetBounds(0,Height-reserved,Width,h);if(actions!=null)actions.SetBounds(0,Height-ah,Width,ah);}
        }finally{arranging=false;}
    }
}

sealed class InspectorText : Label {
    public bool Wrap;
    Font face;
    readonly int weight;
    float physicalSize;
    public InspectorText(float size=0,int weight=400){
        physicalSize=size;
        this.weight=weight;
        if(size>0)Font=face=UiTypography.Make(size,weight);
    }
    protected override void ScaleControl(SizeF factor,BoundsSpecified specified){
        base.ScaleControl(factor,specified);
        if(face==null||factor.Height<=0||Math.Abs(factor.Height-1)<.001F||(specified&BoundsSpecified.Height)==0)return;
        physicalSize*=factor.Height;UiTypography.SetGdi(this,ref face,physicalSize,weight);
    }
    protected override void Dispose(bool disposing){
        base.Dispose(disposing);
        if(disposing&&face!=null){face.Dispose();face=null;}
    }
    protected override void OnPaint(PaintEventArgs e){
        var format=TextFormatFlags.NoPadding|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix;
        format|=Wrap?TextFormatFlags.WordBreak:TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine;
        TextRenderer.DrawText(e.Graphics,Text,Font,ClientRectangle,Enabled?ForeColor:Theme.Disabled,format);
    }
}

sealed class ConfigurationInspector : RoundedZone {
    const int TitleHeight=36,RowHeight=56;
    float scale=1F;
    int openColumnRow=-1;
    protected override void ScaleControl(SizeF factor,BoundsSpecified specified){scale*=factor.Height;base.ScaleControl(factor,specified);foreach(Control slot in Controls)if(slot.Dock==DockStyle.Bottom)slot.Padding=new Padding(0,(int)(8*scale),0,0);}
    public int CardHeight{get{return Padding.Vertical+rows.RowStyles.Cast<RowStyle>().Sum(r=>(int)Math.Ceiling(r.Height))+Controls.Cast<Control>().Where(c=>c.Dock==DockStyle.Bottom).Sum(c=>c.Height);}}

    readonly TableLayoutPanel rows=new TableLayoutPanel{AutoSize=true,ColumnCount=2,BackColor=Theme.Surface,Margin=Padding.Empty};
    readonly Dictionary<string,Label> values=new Dictionary<string,Label>();readonly ToolTip tips=Theme.ToolTip();
    public ConfigurationInspector(string title,Action edit=null){
        Plain=true;BackColor=Theme.Surface;Padding=new Padding(10,8,10,10);
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));
        rows.RowCount=1;rows.RowStyles.Add(new RowStyle(SizeType.Absolute,TitleHeight));
        var heading=new InspectorText(13,700){Text=title,ForeColor=Theme.Text,Dock=DockStyle.Fill,Margin=Padding.Empty};
        rows.Controls.Add(heading,0,0);rows.SetColumnSpan(heading,2);
        Controls.Add(new ScrollSurface(rows){Dock=DockStyle.Fill,BackColor=Theme.Surface});
        if(edit!=null){var button=Theme.Button("Изменить параметры",edit);AddAction(button);}
    }
    public void AddAction(Control action){
        action.Dock=DockStyle.Fill;action.Margin=Padding.Empty;action.AutoSize=false;
        if(action is Button){action.BackColor=Theme.ButtonFill;action.Padding=new Padding(8,4,8,4);}
        var flow=action as FlowLayoutPanel;
        if(flow!=null){
            flow.BackColor=Theme.Surface;flow.FlowDirection=FlowDirection.TopDown;flow.WrapContents=false;flow.Padding=Padding.Empty;
            int height=0;foreach(Control child in flow.Controls){child.AutoSize=false;child.MinimumSize=Size.Empty;child.Margin=new Padding(0,0,0,8);height+=child.Height+8;}
            action.Height=Math.Max(36,height-8);
            flow.SizeChanged+=(s,e)=>{foreach(Control child in flow.Controls)child.Width=flow.ClientSize.Width;};
        }
        var slot=new BufferedPanel{Dock=DockStyle.Bottom,BackColor=Theme.Surface,Padding=new Padding(0,8,0,0),Height=Math.Max(40,action.Height)+8};
        slot.Controls.Add(action);Controls.Add(slot);
    }
    public void Value(string key,string value){
        bool media=key=="ISO"||key=="Диск";
        Label label;
        if(!values.TryGetValue(key,out label)){
            // Media names span both columns. Later metrics can still pair
            // with a short value supplied before the first path.
            int row=rows.RowCount,column=0;
            if(!media&&openColumnRow>=0){row=openColumnRow;column=1;openColumnRow=-1;}
            else{
                if(!media)openColumnRow=row;
                rows.RowCount=row+1;rows.RowStyles.Add(new RowStyle(SizeType.Absolute,RowHeight*scale));
            }
            var cell=new RoundedZone{Plain=true,Dock=DockStyle.Fill,Margin=Padding.Empty,Padding=new Padding(0,(int)(7*scale),media?0:(int)(8*scale),(int)(7*scale)),BackColor=Theme.Surface};
            var caption=new InspectorText(10*scale){Text=key,ForeColor=Theme.Muted,BackColor=Color.Transparent,Dock=DockStyle.Top,Height=(int)(18*scale)};
            label=new InspectorText(12*scale){ForeColor=Theme.Text,BackColor=Color.Transparent,Dock=DockStyle.Fill};
            cell.Controls.Add(label);cell.Controls.Add(caption);rows.Controls.Add(cell,column,row);
            if(media)rows.SetColumnSpan(cell,2);
            values[key]=label;
            tips.SetToolTip(caption,key);
        }
        string shown=media&&!String.IsNullOrEmpty(value)&&value.IndexOfAny(new[]{'\\','/'})>=0?System.IO.Path.GetFileName(value):value;
        if(key=="Ускорение")shown=value=="tcg"?"TCG":value=="whpx"?"WHPX":value=="auto"?"Авто":value;
        // Paths with the same filename can refer to different disks.
        string full=media?value:shown;
        if(label.Text==shown&&tips.GetToolTip(label)==full)return;
        label.Text=shown;label.AccessibleName=key+": "+full;tips.SetToolTip(label,full);if(Parent!=null)Parent.PerformLayout();
    }
    protected override void Dispose(bool disposing){if(disposing)tips.Dispose();base.Dispose(disposing);}
}

sealed class AdapterCards : BufferedPanel {
    readonly AdapterList list=new AdapterList{AccessibleName="Сетевые адаптеры"};
    string signature;
    public AdapterCards(Action edit){BackColor=Theme.Bg;Padding=Padding.Empty;Controls.Add(list);}
    public void ShowAdapters(object[] adapters){
        string next=J.Json().Serialize(adapters);if(signature==next)return;
        list.BeginUpdate();
        try {
            list.Items.Clear();
            foreach(var nic in adapters){
                string type=J.S(nic,"type"),mode=J.S(nic,"mode");
                string kind=type=="user"?"NAT":type=="tap"?"TAP":type=="socket"?(mode=="mcast"?"MCAST":"TCP"):type;
                string target=type=="user"?J.S(nic,"net"):type=="tap"?J.S(nic,"ifname"):J.S(nic,"address");
                string port=J.S(nic,"port");
                if(type=="socket"&&port.Length>0)target+=":"+port;
                list.Items.Add(new AdapterRow(new[]{J.S(nic,"id"),kind,J.S(nic,"model"),J.S(nic,"mac","Авто"),target.Length==0?"—":target}));
            }
            signature=next;
        } finally {list.EndUpdate();}
    }
}

sealed class CardMenuTrigger : BufferedPanel,IThemeAware {
    Action<Control> openMenu;
    bool hover,pressed;
    public Action<Control> OpenMenu { get{return openMenu;} set{openMenu=value;Visible=value!=null;} }
    public CardMenuTrigger(string accessibleName,Action<Control> openMenu=null) {
        this.openMenu=openMenu;Visible=openMenu!=null;
        AccessibleRole=AccessibleRole.PushButton;AccessibleName=accessibleName;
        Cursor=Cursors.Hand;TabStop=true;Size=new Size(24,24);BackColor=Theme.Panel;
        MouseEnter+=(s,e)=>{if(!hover){hover=true;Invalidate();}};
        MouseLeave+=(s,e)=>{if(hover||pressed){hover=false;pressed=false;Invalidate();}};
        MouseDown+=(s,e)=>{if(e.Button==MouseButtons.Left){pressed=true;Invalidate();}};
        MouseCaptureChanged+=(s,e)=>{if(pressed){pressed=false;Invalidate();}};
        MouseUp+=(s,e)=>{if(pressed){pressed=false;Invalidate();}};
        Click+=(s,e)=>Trigger();
    }
    internal void Trigger() { if(Enabled&&openMenu!=null)openMenu(this); }
    public void RefreshTheme() { Invalidate(); }
    protected override bool IsInputKey(Keys keyData) { return (keyData&Keys.KeyCode)==Keys.Space||(keyData&Keys.KeyCode)==Keys.Enter||base.IsInputKey(keyData); }
    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if(e.KeyCode==Keys.Space||e.KeyCode==Keys.Enter){e.Handled=true;e.SuppressKeyPress=true;Trigger();}
    }
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
    protected override void OnPaintBackground(PaintEventArgs e) {
        e.Graphics.Clear(BackColor);
        if(Enabled&&!Theme.HighContrast&&(hover||pressed)){
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            using(var path=Drawing.Rounded(new Rectangle(1,1,Math.Max(1,Width-3),Math.Max(1,Height-3)),5))
            using(var fill=new SolidBrush(pressed?Theme.Pressed:Theme.Hover))
                e.Graphics.FillPath(fill,path);
        }
    }
    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);
        e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
        Color dotColor=Theme.HighContrast?Theme.Text:(hover||pressed||Focused?Theme.Text:Theme.Muted);
        float d=Math.Max(2.5F,Width*0.13F);
        float gap=Math.Max(d+2F,Width*0.23F);
        float cx=Width/2F,cy=Height/2F;
        using(var brush=new SolidBrush(dotColor)){
            for(int i=-1;i<=1;i++)
                e.Graphics.FillEllipse(brush,cx+i*gap-d/2F,cy-d/2F,d,d);
        }
        if(Focused&&ShowFocusCues&&Width>4&&Height>4)
            using(var pen=new Pen(Theme.Focus,1F))
                e.Graphics.DrawRectangle(pen,1,1,Width-3,Height-3);
    }
}

sealed class LibraryCard : BufferedPanel,IThemeAware {
    Image logo;readonly string imageOwner=GraphicsResources.Owner("library-logo");
    public Image Logo {get{return logo;}set{if(Object.ReferenceEquals(logo,value))return;var previous=logo;logo=value;GraphicsResources.Set(imageOwner,"visible-logos",GraphicsResources.ImageBytes(value));if(previous!=null)previous.Dispose();Invalidate();}}public string ReferenceIcon;
    readonly InspectorText title=new InspectorText(),subtitle=new InspectorText();
    readonly CardMenuTrigger menuTrigger=new CardMenuTrigger("Действия машины");
    readonly ToolTip tooltip=Theme.ToolTip();
    readonly Color identity;
    Font titleFont,statusFont;
    float scale=1F;
    bool hover,pressed,arranging;
    bool Selected {get{return BackColor==Theme.Card;}}
    public Action<Control> MenuRequested {get{return menuTrigger.OpenMenu;}set{menuTrigger.OpenMenu=value;ArrangeText();Invalidate();}}
    public string Status { get;private set; }
    public LibraryCard(string name,string label,Color identity) {
        Tag=name;this.identity=identity;Height=52;Width=222;Margin=new Padding(0,0,0,4);
        BackColor=Theme.Panel;Cursor=Cursors.Hand;AccessibleRole=AccessibleRole.ListItem;TabStop=true;
        AccessibleName=label+" / "+name;
        title.Text=label;subtitle.Text=name;
        foreach(var text in new[]{title,subtitle}) { text.AutoSize=false;text.BackColor=Color.Transparent;Controls.Add(text); }
        Controls.Add(menuTrigger);
        tooltip.SetToolTip(menuTrigger,"Управление машиной");
        foreach(Control part in new Control[]{this,title,subtitle}){
            part.MouseEnter+=(s,e)=>{if(!hover){hover=true;UpdateMenuBackground();Invalidate(true);}};
            part.MouseLeave+=(s,e)=>{if(hover&&IsHandleCreated&&!ClientRectangle.Contains(PointToClient(Cursor.Position))){hover=false;UpdateMenuBackground();Invalidate(true);}};
            part.MouseDown+=(s,e)=>{if(e.Button==MouseButtons.Left){pressed=true;UpdateMenuBackground();Invalidate(true);}};
            part.MouseCaptureChanged+=(s,e)=>{if(pressed){pressed=false;UpdateMenuBackground();Invalidate(true);}};
            part.MouseUp+=(s,e)=>{if(pressed){pressed=false;UpdateMenuBackground();Invalidate(true);}};
        }
        SetScale(1F);RefreshTheme();
    }
    void UpdateMenuBackground(){
        Color fill=Selected?Theme.Selected:Theme.Panel;
        if(Enabled&&!Theme.HighContrast){
            if(pressed)fill=Theme.Pressed;
            else if(hover&&!Selected)fill=Theme.Hover;
        }
        if(menuTrigger.BackColor!=fill)menuTrigger.BackColor=fill;
    }
    public void SetStatus(string value) {
        if(value==Status) return;
        Status=value;AccessibleDescription=Theme.State(value);subtitle.Text=AccessibleDescription;
        string details=AccessibleName+" · "+AccessibleDescription;tooltip.SetToolTip(this,details);tooltip.SetToolTip(title,details);tooltip.SetToolTip(subtitle,details);
        Invalidate(new Rectangle(0,0,Px(5),Height));
        Invalidate(new Rectangle(Math.Max(0,Width-Px(48)),0,Px(48),Height));
    }
    int Px(int units){return (int)Math.Round(units*scale);}
    internal static int MeasureHeight(string label,Font font,int width,float scale){
        int available=Math.Max(1,width-(int)Math.Round(70*scale));
        int text=TextRenderer.MeasureText(label,font,new Size(available,Int32.MaxValue),TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding).Height;
        return (int)Math.Round(36*scale)+Math.Max((int)Math.Round(21*scale),Math.Min(text+2,(int)Math.Round(40*scale)));
    }
    void SetScale(float factor){
        if(factor<=0||titleFont!=null&&Math.Abs(factor-scale)<.001F)return;
        scale=factor;
        UiTypography.SetGdi(title,ref titleFont,11*scale,500);
        UiTypography.SetGdi(subtitle,ref statusFont,10*scale,400);
        ArrangeText();
    }
    protected override void OnParentChanged(EventArgs e){
        base.OnParentChanged(e);
        var panel=Parent as VirtualLibraryPanel;if(panel!=null)SetScale(panel.RowScale);
    }
    protected override void ScaleControl(SizeF factor,BoundsSpecified specified){
        base.ScaleControl(factor,specified);
        var panel=Parent as VirtualLibraryPanel;
        if((specified&BoundsSpecified.Width)!=0)SetScale(panel==null?scale*factor.Width:panel.RowScale);
    }
    public void RefreshTheme(){
        title.ForeColor=Selected?Theme.OnSelected:Theme.Text;
        subtitle.ForeColor=Selected&&Theme.HighContrast?Theme.OnSelected:Theme.Muted;
        UpdateMenuBackground();
        menuTrigger.RefreshTheme();
        Invalidate(true);
    }
    protected override void OnBackColorChanged(EventArgs e){
        base.OnBackColorChanged(e);if(title!=null&&subtitle!=null)RefreshTheme();
    }
    protected override void OnSizeChanged(EventArgs e) {
        base.OnSizeChanged(e);if(title==null)return;ArrangeText();
    }
    protected override void OnLayout(LayoutEventArgs e){base.OnLayout(e);ArrangeText();}
    void ArrangeText(){
        if(titleFont==null||arranging||Disposing||IsDisposed)return;
        arranging=true;
        try {
            int width=Math.Max(1,Width-Px(70)),desired=MeasureHeight(title.Text,titleFont,Width,scale);
            int lines=desired-Px(36);title.Wrap=lines>Px(21);
            title.SetBounds(Px(36),Px(8),width,lines);
            subtitle.SetBounds(title.Left,title.Bottom+Px(1),width,Px(18));
            int buttonSize=Px(24);
            menuTrigger.SetBounds(Math.Max(0,Width-buttonSize-Px(6)),Math.Max(0,(desired-buttonSize)/2),buttonSize,buttonSize);
            if(Height!=desired)Height=desired;
        } finally {arranging=false;}
    }
    protected override bool IsInputKey(Keys keyData){return new[]{Keys.Up,Keys.Down,Keys.Enter,Keys.Space}.Contains(keyData&Keys.KeyCode)||base.IsInputKey(keyData);}
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
    protected override void OnPaintBackground(PaintEventArgs e) {
        Color fill=Selected?Theme.Selected:Theme.Panel;
        if(Enabled&&!Theme.HighContrast){
            if(pressed)fill=Theme.Pressed;
            else if(hover&&!Selected)fill=Theme.Hover;
        }
        e.Graphics.Clear(fill);
        if(Selected)using(var accent=new SolidBrush(Theme.HighContrast?Theme.OnSelected:Theme.StateColor(Status)))e.Graphics.FillRectangle(accent,0,0,Px(4),Height);
    }
    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
        var icon=new Rectangle(Px(8),(Height-Px(20))/2,Px(20),Px(20));
        if(Logo!=null){
            float fit=Math.Min((float)icon.Width/Logo.Width,(float)icon.Height/Logo.Height);
            int w=Math.Max(1,(int)(Logo.Width*fit)),h=Math.Max(1,(int)(Logo.Height*fit));
            e.Graphics.InterpolationMode=InterpolationMode.HighQualityBicubic;e.Graphics.DrawImage(Logo,new Rectangle(icon.X+(icon.Width-w)/2,icon.Y+(icon.Height-h)/2,w,h));
        } else if(ReferenceIcon!=null)ReferenceIcons.Draw(e.Graphics,ReferenceIcon,icon,Selected?Theme.OnSelected:Theme.Muted);
        else{
            icon.Inflate(-Px(4),-Px(4));
            using(var fill=new SolidBrush(identity))using(var outline=new Pen(Theme.Border)){e.Graphics.FillEllipse(fill,icon);e.Graphics.DrawEllipse(outline,icon);}
        }
        if(Focused&&ShowFocusCues&&Width>8&&Height>8)using(var pen=new Pen(Selected&&Theme.HighContrast?Theme.OnSelected:Theme.Focus,scale))e.Graphics.DrawRectangle(pen,2,2,Width-5,Height-5);
    }
    protected override void Dispose(bool disposing) {
        if(disposing){tooltip.Dispose();Logo=null;}
        base.Dispose(disposing);
        if(disposing){if(titleFont!=null)titleFont.Dispose();if(statusFont!=null)statusFont.Dispose();titleFont=statusFont=null;}
    }
}

class RoundedZone : BufferedPanel {
    public bool Plain;
    protected override void OnPaintBackground(PaintEventArgs e){
        if(Plain||Width<=1||Height<=1){e.Graphics.Clear(BackColor);return;}
        if(Parent==null)e.Graphics.Clear(Theme.Bg);
        else{var saved=e.Graphics.Save();e.Graphics.TranslateTransform(-Left,-Top);using(var parentPaint=new PaintEventArgs(e.Graphics,new Rectangle(Left,Top,Width,Height))){InvokePaintBackground(Parent,parentPaint);InvokePaint(Parent,parentPaint);}e.Graphics.Restore(saved);}
        e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
        using(var path=Drawing.Rounded(new Rectangle(0,0,Width-1,Height-1),Theme.ControlRadius))using(var fill=new SolidBrush(BackColor))using(var pen=new Pen(Theme.Line)){e.Graphics.FillPath(fill,path);e.Graphics.DrawPath(pen,path);}
    }
    protected override void OnSizeChanged(EventArgs e){base.OnSizeChanged(e);if(Region!=null){var previous=Region;Region=null;previous.Dispose();}}

}

static class Drawing {
    public static GraphicsPath Rounded(Rectangle bounds,int radius) {
        int diameter=Math.Min(radius*2,Math.Min(bounds.Width,bounds.Height));
        var path=new GraphicsPath();
        if(diameter<1){path.AddRectangle(bounds);return path;}
        path.AddArc(bounds.Left,bounds.Top,diameter,diameter,180,90);
        path.AddArc(bounds.Right-diameter,bounds.Top,diameter,diameter,270,90);
        path.AddArc(bounds.Right-diameter,bounds.Bottom-diameter,diameter,diameter,0,90);
        path.AddArc(bounds.Left,bounds.Bottom-diameter,diameter,diameter,90,90);path.CloseFigure();return path;
    }
}

sealed class MonitorEmblem : Control {
    readonly string imageOwner=GraphicsResources.Owner("emblem-logo");
    public string ReferenceIcon="cpu";Image logo;public Image Logo {get{return logo;}set{if(ReferenceEquals(logo,value))return;var previous=logo;logo=value;GraphicsResources.Set(imageOwner,"visible-logos",GraphicsResources.ImageBytes(value));if(previous!=null)previous.Dispose();Invalidate();}}
    protected override void Dispose(bool disposing){if(disposing)Logo=null;base.Dispose(disposing);}
    public MonitorEmblem(){Size=new Size(66,66);SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer,true);AccessibleName="Виртуальная машина";}
    protected override void OnPaint(PaintEventArgs e) {
        e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
        using(var fill=new SolidBrush(Theme.Surface))e.Graphics.FillEllipse(fill,0,0,Width-1,Height-1);
        float side=Math.Max(1,Math.Min(Width,Height)*.58F);
        if(logo==null&&ReferenceIcon!=null){ReferenceIcons.Draw(e.Graphics,ReferenceIcon,new RectangleF((Width-side)/2F,(Height-side)/2F,side,side),Theme.Text);return;}
        if(logo!=null){
            e.Graphics.InterpolationMode=InterpolationMode.HighQualityBicubic;float scale=Math.Min(side/logo.Width,side/logo.Height);
            int width=Math.Max(1,(int)(logo.Width*scale)),height=Math.Max(1,(int)(logo.Height*scale));e.Graphics.DrawImage(logo,new Rectangle((Width-width)/2,(Height-height)/2,width,height));return;
        }
        float sx=Width/66F,sy=Height/66F;e.Graphics.ScaleTransform(sx,sy);
        using(var pen=new Pen(Theme.Accent,1.7F)) {
            e.Graphics.DrawRectangle(pen,18,19,30,22);e.Graphics.DrawLine(pen,33,41,33,47);e.Graphics.DrawLine(pen,25,48,41,48);
        }
    }
}

sealed class WorkspaceTabs : UserControl,IThemeAware {
    float scale=1F,tabSize=11F;
    Font tabFont;
    protected override void ScaleControl(SizeF factor,BoundsSpecified specified){
        if((specified&BoundsSpecified.Width)!=0)scale*=factor.Width;
        base.ScaleControl(factor,specified);UpdateTabFont();UpdateNavigationHeight();
    }
    void UpdateTabFont(){
        float size=UiTypography.LogicalPixels(tabSize*scale);
        if(size<=0||tabFont!=null&&Math.Abs(tabFont.Size-size)<.001F)return;
        var old=tabFont;navigation.Font=tabFont=UiTypography.Make(size,500);
        if(old!=null)old.Dispose();
    }
    protected override void Dispose(bool disposing){
        base.Dispose(disposing);
        if(disposing&&tabFont!=null){tabFont.Dispose();tabFont=null;}
    }
    float navigationLineHeight=36;
    readonly FlowLayoutPanel navigation=Theme.Flow();
    readonly Panel body=new BufferedPanel { Dock=DockStyle.Fill,Padding=new Padding(0,20,0,0) };
    sealed class Page {
        internal Control Content;
        internal Func<Control> Build;
    }
    readonly List<Page> pages=new List<Page>();
    readonly List<Button> buttons=new List<Button>();
    readonly SelectionMotion selectionMotion=new SelectionMotion();
    readonly PageFocus pageFocus=new PageFocus();
    int selected=-1;
    public event EventHandler SelectionChanged;
    public int SelectedIndex {
        get { return selected; }
        set {
            if(value==selected)return;
            if(value<0||value>=pages.Count)throw new ArgumentOutOfRangeException("value");
            bool switching=selected>=0;
            bool restoreFocus=switching&&pageFocus.Remember(pages[selected].Content);
            var next=pages[value];
            body.SuspendLayout();
            try {
                if(next.Content==null){
                    next.Content=next.Build();
                    next.Build=null;
                    if(Math.Abs(scale-1F)>.001F)next.Content.Scale(new SizeF(scale,scale));
                    AttachPage(next.Content);
                }
                if(switching)pages[selected].Content.Visible=false;
                selected=value;
                next.Content.Visible=true;
                next.Content.BringToFront();
            } finally { body.ResumeLayout(true); }
            selectionMotion.Start(navigation, buttons[value], switching);
            for(int index=0;index<buttons.Count;index++) { buttons[index].ForeColor=index==value?Theme.Link:Theme.Muted;buttons[index].Invalidate(); }
            if(SelectionChanged!=null)SelectionChanged(this,EventArgs.Empty);
            if(restoreFocus&&selected==value)pageFocus.Restore(next.Content);
        }
    }
    public WorkspaceTabs() {
        Height=260;BackColor=Theme.Bg;Font=MotionPaint.Font("Arial",10);navigation.Height=36;navigation.AutoSize=false;navigation.Dock=DockStyle.Top;
        UpdateTabFont();Controls.Add(body);Controls.Add(navigation);Resize+=(sender,args)=>UpdateNavigationHeight();
    }
    static void StyleTab(Button button){
        button.BackColor=Theme.Bg;
        button.FlatAppearance.BorderSize=0;
        button.FlatAppearance.MouseOverBackColor=Theme.Bg;
        button.FlatAppearance.MouseDownBackColor=Theme.Bg;
    }
    public void RefreshTheme(){
        foreach(var button in navigation.Controls.OfType<Button>())StyleTab(button);
    }
    sealed class InfoButton : PolarButton {
        protected override void OnPaint(PaintEventArgs e){
            var g=e.Graphics;
            g.Clear(Theme.Bg);
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float unit=Math.Min(Width*.75F,Height)/36F,x=Width/2F,y=Height/2F-5*unit;
            Color color=Hovered||Focused?Theme.Accent:Theme.Muted;
            using(var pen=new Pen(color,1.7F*unit))
            using(var dot=new SolidBrush(color)){
                g.DrawEllipse(pen,x-9*unit,y-9*unit,18*unit,18*unit);
                g.FillEllipse(dot,x-1.2F*unit,y-5*unit,2.4F*unit,2.4F*unit);
                g.DrawLine(pen,x,y-unit,x,y+5*unit);
            }
            if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(g,ClientRectangle);
        }
    }
    InfoButton help;
    BufferedPanel helpRow;
    public void AddHelp(Action open){
        help=new InfoButton{AccessibleName="Справка о стендах",TabIndex=1};
        help.Click+=(s,e)=>open();
        helpRow=new BufferedPanel{Dock=DockStyle.Top,BackColor=Theme.Bg};
        navigation.Dock=DockStyle.Fill;
        help.Dock=DockStyle.Right;
        helpRow.Controls.Add(navigation);helpRow.Controls.Add(help);
        Controls.Add(helpRow);UpdateNavigationHeight();
    }
    void UpdateNavigationHeight(){
        int reserved=help==null?0:(int)Math.Round(48*scale);
        if(help!=null)help.Width=reserved;
        int width=Math.Max(150,ClientSize.Width-reserved),line=0,rows=1,lineHeight=(int)Math.Ceiling(navigationLineHeight*scale);
        foreach(Control item in navigation.Controls){var preferred=item.PreferredSize;int needed=preferred.Width+item.Margin.Horizontal;if(line>0&&line+needed>width){rows++;line=0;}line+=needed;lineHeight=Math.Max(lineHeight,preferred.Height+item.Margin.Vertical);}
        var bar=helpRow??(Control)navigation;
        int height=rows*lineHeight;if(bar.Height!=height)bar.Height=height;
    }
    public void NetworkPresentation(){navigationLineHeight=46;tabSize=10;UpdateTabFont();body.Padding=new Padding(0,17,0,0);foreach(var button in buttons){button.Margin=new Padding(0,0,(int)(12*scale),0);button.Padding=new Padding((int)(3*scale),0,(int)(3*scale),(int)(4*scale));}UpdateNavigationHeight();}
    public void FitAuxiliaryNavigation(){tabSize=9.5F;UpdateTabFont();foreach(var button in buttons){button.Margin=new Padding(0,0,(int)(16*scale),0);button.Padding=new Padding(0,0,0,(int)(11*scale));}UpdateNavigationHeight();}
    public void CompactLogsPresentation(){body.Padding=new Padding(0,6,0,0);navigation.Padding=new Padding((int)(14*scale),0,(int)(14*scale),0);UpdateNavigationHeight();}
    public void Add(string title,Control page) {
        Register(title,new Page{Content=page});
        AttachPage(page);
        if(selected<0)SelectedIndex=0;
    }
    public void AddLazy(string title,Func<Control> build) {
        Register(title,new Page{Build=build});
    }
    void AttachPage(Control page) {
        page.Dock=DockStyle.Fill;
        page.Visible=false;
        body.Controls.Add(page);
    }
    void Register(string title,Page page) {
        int index=pages.Count;pages.Add(page);
        var button=new Button { Text=title,AutoSize=true,MinimumSize=new Size(0,32),FlatStyle=FlatStyle.Flat,BackColor=Theme.Bg,ForeColor=Theme.Muted,Padding=new Padding(0,0,0,11),Margin=new Padding(0,0,24,0),Cursor=Cursors.Hand };
        StyleTab(button);
        button.MouseEnter+=(sender,args)=>{if(selected!=index)button.ForeColor=Theme.Text;};
        button.MouseLeave+=(sender,args)=>{if(selected!=index)button.ForeColor=Theme.Muted;};
        button.Paint+=(sender,args)=>{if(selected==index)using(var pen=new Pen(MotionPaint.Mix(Theme.Bg,Theme.Focus,selectionMotion.Amount(button)),2*scale))args.Graphics.DrawLine(pen,0,button.Height-2*scale,button.Width,button.Height-2*scale);};
        button.Click+=(sender,args)=>SelectedIndex=index;buttons.Add(button);navigation.Controls.Add(button);
        UpdateNavigationHeight();
    }
    // A command tab opens the existing catalog without inventing an embedded snapshot view.
    public void AddAction(string title,Action action,int position){
        var button=new Button{Text=title,AutoSize=true,MinimumSize=new Size(0,32),FlatStyle=FlatStyle.Flat,BackColor=Theme.Bg,ForeColor=Theme.Muted,Padding=new Padding(0,0,0,11),Margin=new Padding(0,0,24,0),Cursor=Cursors.Hand};
        StyleTab(button);button.Click+=(s,e)=>action();navigation.Controls.Add(button);navigation.Controls.SetChildIndex(button,position);UpdateNavigationHeight();
    }
}

sealed class NightMenuColors : ProfessionalColorTable {
    public override Color ToolStripDropDownBackground { get { return Theme.Panel; } }
    public override Color MenuItemSelected { get { return Theme.Selected; } }
    public override Color MenuItemSelectedGradientBegin { get { return Theme.Selected; } }
    public override Color MenuItemSelectedGradientEnd { get { return Theme.Selected; } }
    public override Color MenuItemBorder { get { return Theme.Line; } }
    public override Color MenuBorder { get { return Theme.Line; } }
    public override Color ImageMarginGradientBegin { get { return Theme.Panel; } }
    public override Color ImageMarginGradientMiddle { get { return Theme.Panel; } }
    public override Color ImageMarginGradientEnd { get { return Theme.Panel; } }
}

sealed class NightMenuRenderer : ToolStripProfessionalRenderer {
    public sealed class MenuCommand : ToolStripMenuItem {
        public bool Danger {get;set;}
        public MenuCommand(string text,EventHandler click):base(text,null,click){}
    }
    public NightMenuRenderer():base(new NightMenuColors()){}
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e){
        using(var fill=new SolidBrush(e.ToolStrip is ContextMenuStrip?Theme.Panel:e.ToolStrip.BackColor))e.Graphics.FillRectangle(fill,e.AffectedBounds);
    }
    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e){
        using(var line=new Pen(Theme.Line))e.Graphics.DrawLine(line,10,e.Item.Height/2,e.Item.Width-10,e.Item.Height/2);
    }
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e){
        // Drop-down items can extend under the native right-hand margin.
        int width=Math.Min(e.Item.Width,e.ToolStrip.ClientSize.Width-e.Item.Bounds.Left);
        var bounds=new Rectangle(3,2,width-7,e.Item.Height-4);
        if(e.Item.Selected&&e.Item.Enabled&&bounds.Width>0&&bounds.Height>0){
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            using(var path=Drawing.Rounded(bounds,Theme.ControlRadius))using(var brush=new SolidBrush(e.Item.Pressed&&!Theme.HighContrast?Theme.Pressed:Theme.Selected))e.Graphics.FillPath(brush,path);
        }
        var item=e.Item as ToolStripMenuItem;
        if(item!=null&&(item.Checked||item.Selected&&item.Enabled))
            using(var brush=new SolidBrush(item.Checked?Theme.Accent:Theme.Focus))e.Graphics.FillRectangle(brush,4,8,3,Math.Max(1,e.Item.Height-16));
    }
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e){e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;using(var path=Drawing.Rounded(new Rectangle(0,0,e.ToolStrip.Width-1,e.ToolStrip.Height-1),Theme.WindowRadius))using(var pen=new Pen(Theme.Line))e.Graphics.DrawPath(pen,path);}
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e){}
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e){
        var item=e.Item as MenuCommand;
        int inset=e.Item.Padding.Left;
        var bounds=new Rectangle(inset,0,Math.Max(1,e.Item.Width-e.Item.Padding.Horizontal),e.Item.Height);
        Color ink=!e.Item.Enabled?Theme.Disabled:item!=null&&item.Danger&&!Theme.HighContrast?Theme.Red:e.Item.Selected?Theme.OnSelected:Theme.Text;
        TextRenderer.DrawText(e.Graphics,e.Text,e.TextFont,bounds,ink,TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis);
    }
    public static ContextMenuStrip Create(System.ComponentModel.IContainer owner=null){
        var menu=owner==null?new ContextMenuStrip():new ContextMenuStrip(owner);
        menu.ShowImageMargin=false;menu.ShowCheckMargin=false;menu.Renderer=new NightMenuRenderer();
        Font face=null;
        Action style=()=>{
            menu.BackColor=Theme.Panel;menu.ForeColor=Theme.Text;
            float scale=(menu.SourceControl??menu).DeviceDpi/96F;
            float size=UiTypography.LogicalPixels(13*scale);
            if(face==null||Math.Abs(size-face.Size)>.01F){
                var previous=face;face=UiTypography.Make(size);menu.Font=face;
                if(previous!=null)previous.Dispose();
            }
            menu.Padding=new Padding((int)Math.Round(6*scale));
            int x=(int)Math.Round(16*scale),y=(int)Math.Round(10*scale);
            foreach(var command in menu.Items.OfType<MenuCommand>())command.Padding=new Padding(x,y,x,y);
        };
        Action round=()=>{if(menu.Width<1||menu.Height<1)return;using(var path=Drawing.Rounded(menu.ClientRectangle,Theme.WindowRadius)){var old=menu.Region;menu.Region=new Region(path);if(old!=null)old.Dispose();}};
        style();
        menu.SizeChanged+=(s,e)=>round();
        menu.Opening+=(s,e)=>style();
        EventHandler changed=(s,e)=>{if(!menu.IsDisposed&&menu.Visible){style();menu.Invalidate();}};
        menu.Opened+=(s,e)=>{Theme.Changed+=changed;round();if(ReferenceDialogChrome.SmoothCorners(menu)){var old=menu.Region;menu.Region=null;if(old!=null)old.Dispose();}};
        menu.Closed+=(s,e)=>Theme.Changed-=changed;
        menu.Disposed+=(s,e)=>{Theme.Changed-=changed;if(face!=null){face.Dispose();face=null;}};
        return menu;
    }
    public static MenuCommand Add(ContextMenuStrip menu,string text,EventHandler click){
        var item=new MenuCommand(text,click){Padding=new Padding(16,10,16,10)};
        menu.Items.Add(item);
        return item;
    }
}

sealed class LaunchModeSelector : PolarButton, IThemeAware {
    static readonly string[] Modes={"Обычный запуск","Запуск из снимка"};
    int selected=-1;
    float modeScale=1F;
    float ModeScale{get{return Math.Max(DeviceDpi/96F,modeScale);}}
    public event EventHandler SelectedIndexChanged;
    public int SelectedIndex {
        get{return selected;}
        set{
            if(value<0||value>1)throw new ArgumentOutOfRangeException("value");
            if(value==selected)return;selected=value;
            Text=Modes[value];
            ApplyModeTheme();
            AccessibleDescription=Text+". Переключить на "+(value==1?"обычный запуск":"запуск со снимка")+".";
            modeTip.SetToolTip(this,AccessibleDescription);Invalidate();
            if(SelectedIndexChanged!=null)SelectedIndexChanged(this,EventArgs.Empty);
        }
    }
    readonly ToolTip modeTip=Theme.ToolTip();
    void ApplyModeTheme(){
        Primary=selected==1;
        BackColor=Theme.ButtonFill;
        ForeColor=selected==1?Theme.OnAccent:Theme.Text;
    }
    public void RefreshTheme(){ApplyModeTheme();Invalidate();}
    void SwitchGeometry(out int trackW,out int trackH,out int rightPad,out int gap,out int leftPad,out int vPad){
        float s=ModeScale;
        int targetH=Height>0?Height:(int)Math.Round(36*s);
        trackH=Math.Min(Math.Max(12,targetH-10),Math.Max(16,(int)Math.Round(18*s)));
        trackW=trackH*2;
        rightPad=Math.Max(8,(int)Math.Round(10*s));
        gap=Math.Max(8,(int)Math.Round(10*s));
        leftPad=Math.Max(10,(int)Math.Round(12*s));
        vPad=Math.Max(5,(int)Math.Round(6*s));
    }
    void UpdateMetrics(){
        int trackW,trackH,rightPad,gap,leftPad,vPad;
        SwitchGeometry(out trackW,out trackH,out rightPad,out gap,out leftPad,out vPad);
        var next=new Padding(leftPad,vPad,rightPad+trackW+gap,vPad);
        if(Padding!=next)Padding=next;
    }
    void EnsureFits(){
        UpdateMetrics();
        if(Parent!=null)return;
        var pref=GetPreferredSize(Size.Empty);
        if(Width<pref.Width||Height<pref.Height)Size=new Size(Math.Max(Width,pref.Width),Math.Max(Height,pref.Height));
    }
    protected override void ScaleControl(SizeF factor,BoundsSpecified specified){
        modeScale*=factor.Width;
        base.ScaleControl(factor,specified);
        EnsureFits();
    }
    protected override void OnDpiChangedAfterParent(EventArgs e){
        base.OnDpiChangedAfterParent(e);
        EnsureFits();
    }
    protected override void OnFontChanged(EventArgs e){
        base.OnFontChanged(e);
        UpdateMetrics();
    }
    public override Size GetPreferredSize(Size proposed){
        UpdateMetrics();
        const TextFormatFlags single=TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding;
        int textW=0,textH=0;
        foreach(string label in Modes){
            var measured=TextRenderer.MeasureText(label,Font,Size.Empty,single);
            if(measured.Width>textW)textW=measured.Width;
            if(measured.Height>textH)textH=measured.Height;
        }
        float s=ModeScale;
        return new Size(Math.Max(MinimumSize.Width,Math.Max((int)Math.Round(194*s),textW+Padding.Horizontal+6)),
            Math.Max(MinimumSize.Height,Math.Max((int)Math.Round(34*s),textH+Padding.Vertical+2)));
    }
    protected override void Dispose(bool disposing){if(disposing&&modeTip!=null)modeTip.Dispose();base.Dispose(disposing);}
    protected override void OnPaint(PaintEventArgs e){
        UpdateMetrics();
        base.OnPaint(e);
        e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
        if(!Primary&&!Theme.HighContrast&&Width>2&&Height>2){
            int radius=Math.Min(Height/2,(int)Math.Round(Theme.ControlRadius*ModeScale));
            using(var outline=Drawing.Rounded(new Rectangle(0,0,Width-1,Height-1),radius))
            using(var pen=new Pen(Theme.Line))e.Graphics.DrawPath(pen,outline);
        }
        int trackW,trackH,rightPad,gap,leftPad,vPad;
        SwitchGeometry(out trackW,out trackH,out rightPad,out gap,out leftPad,out vPad);
        int x=Width-rightPad-trackW,y=(Height-trackH)/2;
        Color track=Enabled?(selected==1?Theme.OnAccent:Theme.Muted):Theme.Disabled;
        Color thumb=selected==1?Theme.Accent:Theme.Bg;
        using(var path=Drawing.Rounded(new Rectangle(x,y,trackW,trackH),trackH/2))
        using(var brush=new SolidBrush(track))e.Graphics.FillPath(brush,path);
        int inset=Math.Max(2,(int)Math.Round(2*ModeScale));
        int knob=Math.Max(4,trackH-inset*2);
        using(var brush=new SolidBrush(thumb))e.Graphics.FillEllipse(brush,x+inset+selected*(trackW-trackH),y+inset,knob,knob);
    }
    public LaunchModeSelector(){AutoSize=false;TextAlign=ContentAlignment.MiddleLeft;Font=UiTypography.Make(10,500);MinimumSize=Size.Empty;Margin=Padding.Empty;AccessibleName="Режим запуска машины";UpdateMetrics();SelectedIndex=0;Size=GetPreferredSize(Size.Empty);}
    protected override void OnClick(EventArgs e){SelectedIndex=selected==1?0:1;base.OnClick(e);}
}

// Common fixed choices are visible at once. The optional bound selector keeps
// existing form logic and keyboard/programmatic selection behavior intact.
sealed class UniformActionGrid : TableLayoutPanel {
    bool arranging;
    public UniformActionGrid(){Dock=DockStyle.Top;AutoSize=false;Margin=Padding.Empty;Padding=Padding.Empty;BackColor=Theme.Bg;}
    protected override void OnControlAdded(ControlEventArgs e){base.OnControlAdded(e);var button=e.Control as Button;if(button!=null){button.AutoSize=false;button.MinimumSize=Size.Empty;button.Dock=DockStyle.Fill;button.Margin=new Padding(0,0,8,6);button.Padding=new Padding(12,0,12,0);button.Font=UiTypography.Make(10,500);}Arrange();}
    protected override void OnSizeChanged(EventArgs e){base.OnSizeChanged(e);Arrange();}
    void Arrange(){if(arranging||Controls.Count==0)return;arranging=true;SuspendLayout();try{
        int cell=Controls.Cast<Control>().Max(c=>TextRenderer.MeasureText(c.Text,c.Font).Width+c.Padding.Horizontal+c.Margin.Horizontal+8);
        int columns=Math.Max(1,Math.Min(3,ClientSize.Width/Math.Max(1,cell))),rows=(Controls.Count+columns-1)/columns;
        ColumnCount=columns;RowCount=rows;ColumnStyles.Clear();RowStyles.Clear();
        for(int i=0;i<columns;i++)ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100F/columns));
        int rowHeight=(int)Math.Round(46*DeviceDpi/96F);for(int i=0;i<rows;i++)RowStyles.Add(new RowStyle(SizeType.Absolute,rowHeight));
        int index=0;foreach(Control control in Controls){control.MaximumSize=new Size(Math.Max(1,ClientSize.Width/columns-control.Margin.Horizontal),Math.Max(1,rowHeight-control.Margin.Vertical));SetCellPosition(control,new TableLayoutPanelCellPosition(index%columns,index/columns));index++;}
        int height=rows*rowHeight;MinimumSize=new Size(0,height);Height=height;
    }finally{ResumeLayout(true);arranging=false;}}
}

sealed class ChoiceStrip : UserControl {
    readonly Button[] choices;int selected=-1;
    public event EventHandler SelectedIndexChanged;
    public int SelectedIndex {
        get{return selected;}
        set{if(value<0||value>=choices.Length)throw new ArgumentOutOfRangeException("value");if(value==selected)return;selected=value;
            for(int i=0;i<choices.Length;i++){
                var button=(PolarButton)choices[i];
                button.NavigationSelected=i==value;
                button.BackColor=button.NavigationSelected?Theme.Selected:Theme.Card;
                button.ForeColor=button.NavigationSelected?Theme.OnSelected:Theme.Text;
                button.AccessibleDescription=button.NavigationSelected?"Выбрано":"Не выбрано";
                button.Invalidate();
            }
            if(SelectedIndexChanged!=null)SelectedIndexChanged(this,EventArgs.Empty);
        }
    }
    public ChoiceStrip(int columns,params string[] labels){
        int count=Math.Max(1,Math.Min(columns,labels.Length)),rows=(labels.Length+count-1)/count;
        Height=rows*46;Width=count*245;BackColor=Theme.Bg;AccessibleName="Варианты выбора";
        var table=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=count,RowCount=rows,BackColor=Theme.Bg};
        for(int i=0;i<count;i++)table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100F/count));
        for(int i=0;i<rows;i++)table.RowStyles.Add(new RowStyle(SizeType.Percent,100F/rows));
        Action balance=()=>{
            int w=table.ClientSize.Width,h=table.ClientSize.Height;
            if(w<count||h<rows)return;
            table.SuspendLayout();
            try{
                int cw=w/count,crem=w%count,rh=h/rows;
                for(int i=0;i<count;i++){table.ColumnStyles[i].SizeType=SizeType.Absolute;table.ColumnStyles[i].Width=cw+(i<crem?1:0);}
                for(int i=0;i<rows;i++){table.RowStyles[i].SizeType=SizeType.Absolute;table.RowStyles[i].Height=rh;}
            }finally{table.ResumeLayout(true);}
        };
        table.SizeChanged+=(s,e)=>balance();
        choices=new Button[labels.Length];
        for(int i=0;i<labels.Length;i++){int index=i;var button=Theme.Button(labels[i],()=>SelectedIndex=index);button.AutoSize=false;button.MinimumSize=System.Drawing.Size.Empty;button.Dock=DockStyle.Fill;button.Margin=new Padding(0,0,6,6);button.Font=UiTypography.Make(9,500);((PolarButton)button).CornerRadius=Theme.ControlRadius;button.AccessibleName=labels[i];choices[i]=button;table.Controls.Add(button,i%count,i/count);}
        Controls.Add(table);balance();if(labels.Length>0)SelectedIndex=0;
    }
    public void Bind(ThemedSelector selector){
        selector.Dock=DockStyle.None;selector.Size=new Size(1,1);selector.Visible=false;Controls.Add(selector);
        selector.SelectedIndexChanged+=(s,e)=>{if(selector.SelectedIndex>=0)SelectedIndex=selector.SelectedIndex;};
        SelectedIndexChanged+=(s,e)=>{if(selector.SelectedIndex!=SelectedIndex)selector.SelectedIndex=SelectedIndex;};
        if(selector.SelectedIndex>=0)SelectedIndex=selector.SelectedIndex;
    }
}

// Restore editor focus after a programmatic switch from a page. Keyboard
// navigation through the tab buttons keeps focus on those buttons.
sealed class PageFocus {
    readonly Dictionary<Control, WeakReference<Control>> last = new Dictionary<Control, WeakReference<Control>>();

    internal bool Remember(Control page) {
        if (page == null || !page.ContainsFocus) return false;
        var focused = page;
        while (!focused.Focused) {
            var child = focused.Controls.Cast<Control>().FirstOrDefault(control => control.ContainsFocus);
            if (child == null) break;
            focused = child;
        }
        last[page] = new WeakReference<Control>(focused);
        return true;
    }

    internal void Restore(Control page) {
        WeakReference<Control> previous;
        Control focused;
        if (last.TryGetValue(page, out previous) && previous.TryGetTarget(out focused) &&
            !focused.IsDisposed && focused.CanFocus && (focused == page || page.Contains(focused))) {
            focused.Focus();
            return;
        }
        page.SelectNextControl(null, true, true, true, false);
    }
}

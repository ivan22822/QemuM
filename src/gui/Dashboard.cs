using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

// UI-thread state, independent of HWND lifetime. The library key is the VM ID, never its label.
sealed class RunningTabs {
    internal readonly List<string> Order=new List<string>();
    internal readonly Dictionary<string,object> Rows=new Dictionary<string,object>();
    internal readonly Dictionary<string,string> Notes=new Dictionary<string,string>();
    internal readonly Dictionary<string,object> Retry=new Dictionary<string,object>();
    internal readonly HashSet<string> Busy=new HashSet<string>();
    internal readonly HashSet<string> Unknown=new HashSet<string>();
    internal string Active;
    internal bool Current(string name,string epoch){
        return Rows.ContainsKey(name)&&J.S(Rows[name],"epoch")==epoch;
    }
    internal void Finish(string name,string epoch,string text,object retry=null){
        if(!Current(name,epoch))return;
        Notes[name]=text;Busy.Remove(name);
        if(retry!=null)Retry[name]=retry;
    }
    internal void Hide(string name){
        int i=Order.IndexOf(name);if(i<0)return;
        Order.RemoveAt(i);
        if(Active==name)Active=Order.Count==0?null:Order[Math.Min(i,Order.Count-1)];
    }
    internal void Observe(object snapshot){
        var live=J.D(J.V(snapshot,"machines"));var states=J.V(snapshot,"states");
        foreach(string name in Rows.Keys.ToArray()){
            if(live.ContainsKey(name))continue;
            if(J.S(states,name)=="stopped"){
                Hide(name);Rows.Remove(name);Busy.Remove(name);Notes.Remove(name);Retry.Remove(name);Unknown.Remove(name);
            }else Unknown.Add(name);
        }
        foreach(var pair in live){
            if(!Current(pair.Key,J.S(pair.Value,"epoch"))){
                Notes.Remove(pair.Key);Busy.Remove(pair.Key);Retry.Remove(pair.Key);
            }
            Rows[pair.Key]=pair.Value;Unknown.Remove(pair.Key);
        }
    }
    internal void Reveal(IEnumerable<string> names,bool single){
        foreach(var name in names){
            if(!Rows.ContainsKey(name)||Unknown.Contains(name))continue;
            if(!Order.Contains(name))Order.Add(name);
            if(single||Active==null)Active=name;
        }
    }
}

sealed partial class MainWindow {
    readonly RunningTabs running=new RunningTabs();
    readonly Dictionary<string,List<string>> groups=new Dictionary<string,List<string>>();
    RunningWindow dashboard;
    readonly Dictionary<string,DateTime> finishedGroups=new Dictionary<string,DateTime>();
    string requestedVm,groupError="";
    int requestedPid;
    bool restoreDashboard;
    DateTime requestLimit;
    internal void OpenRunning(string name,int pid=0){
        if(Backend==null)return;
        requestedVm=name;requestedPid=pid;restoreDashboard=name==null;
        requestLimit=DateTime.UtcNow.AddSeconds(60);
        if(name!=null&&running.Rows.ContainsKey(name)&&pid==0&&!running.Unknown.Contains(name)){
            running.Reveal(new[]{name},true);requestedVm=null;PresentDashboard(true);
        }
        Poll();
    }
    void WatchStand(string id,object plan){
        groups[id]=J.A(J.V(plan,"order")).Select(Convert.ToString).ToList();
        groupError="";
    }
    object DashboardRequest(){
        return J.O("dashboard",true,"active",running.Active,"jobs",groups.Keys.ToArray());
    }
    void DashboardUnknown(){
        running.Unknown.UnionWith(running.Rows.Keys);
        PresentDashboard(false);
    }
    void ApplyDashboard(object result){
        string previous=running.Active;
        running.Observe(result);
        bool show=false;
        if(restoreDashboard){
            running.Reveal(running.Rows.Keys.OrderBy(n=>n),false);
            show=true;restoreDashboard=false;
            if(running.Active==null)footer.Text="Нет подтверждённых работающих ВМ.";
        }
        if(requestedVm!=null){
            object machine=J.V(J.V(result,"machines"),requestedVm);
            if(machine!=null&&(requestedPid==0||requestedPid==J.N(machine,"pid"))){
                running.Reveal(new[]{requestedVm},true);requestedVm=null;show=true;
            }else if(DateTime.UtcNow>requestLimit){
                footer.Text=requestedVm+" · запуск не подтверждён. Проверь события.";requestedVm=null;
            }
        }
        foreach(var pair in groups.ToArray()){
            object job=J.V(J.V(result,"jobs"),pair.Key);if(job==null)continue;
            var steps=J.V(job,"steps");
            foreach(string name in pair.Value.ToArray()){
                if(!new[]{"qmp-ready","network-ready","tcp-ready","already-running"}.Contains(J.S(steps,name))
                   ||J.V(J.V(result,"machines"),name)==null)continue;
                running.Reveal(new[]{name},false);pair.Value.Remove(name);
                show|=dashboard==null||dashboard.WindowState==FormWindowState.Minimized;
            }
            if(new[]{"completed","failed","cancelled","interrupted"}.Contains(J.S(job,"state"))){
                if(J.S(job,"error")!="")groupError=footer.Text=J.S(job,"error");
                if(!finishedGroups.ContainsKey(pair.Key))finishedGroups[pair.Key]=DateTime.UtcNow;
                bool awaiting=pair.Value.Any(n=>new[]{"qmp-ready","network-ready","tcp-ready","already-running"}.Contains(J.S(steps,n)));
                if(!awaiting||(DateTime.UtcNow-finishedGroups[pair.Key]).TotalSeconds>60){
                    groups.Remove(pair.Key);finishedGroups.Remove(pair.Key);
                }
            }
        }
        PresentDashboard(show);
        if(previous!=running.Active&&running.Active!=null)Post(Poll);
    }
    void PresentDashboard(bool activate){
        if(running.Active==null){if(dashboard!=null)dashboard.Close();return;}
        if(dashboard==null){
            if(!activate||closing)return;
            dashboard=new RunningWindow(this,running);
            dashboard.FormClosed+=(s,e)=>{dashboard=null;running.Order.Clear();running.Active=null;};
            dashboard.Show();
        }
        dashboard.Render(groupError);
        if(activate){
            if(dashboard.WindowState==FormWindowState.Minimized)dashboard.WindowState=FormWindowState.Normal;
            dashboard.Activate();
        }
    }
    internal void RunningSelection(){
        PresentDashboard(false);Poll();
    }
    internal void RunningPage(string name,string page){
        if(page=="events"){OpenLogs(name);return;}
        if(page=="doctor"){RunDoctor(name);return;}
        OpenPanel(name);
        if(selected!=name)return;
        if(page=="snapshots")Snapshots(name);else EditVm(name,page);
    }
    internal async void RunningAction(object row,string title,Func<Task<object>> send,Func<object,string> describe,
                                      Func<object,object> retry=null){
        string name=J.S(row,"id"),epoch=J.S(row,"epoch");
        if(!running.Current(name,epoch)||running.Unknown.Contains(name)||!running.Busy.Add(name))return;
        running.Notes[name]=title+"…";
        PresentDashboard(false);
        try{
            Program.EnsureUiContext();
            object reply=await send();
            if(IsDisposed||closing)return;
            running.Finish(name,epoch,describe(reply),retry==null?null:retry(reply));
        }catch(Exception error){
            if(IsDisposed||closing)return;
            running.Finish(name,epoch,title+" · "+error.Message+" Сверь состояние перед повтором.");
        }
        if(IsDisposed||closing)return;
        if(running.Current(name,epoch))running.Unknown.Add(name);
        stateGeneration++;PresentDashboard(false);Poll();
        if(selectedStand!=null&&J.S(selectedStand,"id")==J.S(row,"stand_id"))RefreshNicCard(J.S(row,"stand_id"));
    }
}

// Vertical tabs keep the VM identity visible even when labels are identical.
sealed class RunningMachineTab : PolarButton {
    internal string Detail;
    internal bool Selected,Paused,Uncertain;
    protected override void OnPaint(PaintEventArgs e){
        Graphics g=e.Graphics;
        g.Clear(Theme.Panel);
        float k=Height/56f;
        var box=new Rectangle(1,1,Width-3,Height-3);
        if(box.Width<1||box.Height<1)return;
        g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using(var path=Drawing.Rounded(box,(int)(Theme.ControlRadius*k)))
        using(var fill=new SolidBrush(Selected?Theme.Selected:Hovered?Theme.Hover:Theme.Panel)){
            g.FillPath(fill,path);
            if(Focused&&ShowFocusCues)using(var pen=new Pen(Theme.Focus,k))g.DrawPath(pen,path);
        }
        var ink=Selected?Theme.OnSelected:Theme.Text;
        ReferenceIcons.Draw(g,"monitor",new RectangleF(13*k,17*k,21*k,21*k),ink);
        using(var dot=new SolidBrush(Uncertain?Theme.Yellow:Paused?Theme.Muted:Theme.Green))
            g.FillEllipse(dot,29*k,32*k,8*k,8*k);
        var flags=TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|
                  TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix;
        int x=(int)(48*k),w=Math.Max(1,Width-x-(int)(9*k));
        using(var title=UiTypography.Gdi(11*k,600))
        using(var secondary=UiTypography.Gdi(10*k)){
            TextRenderer.DrawText(g,Text,title,new Rectangle(x,(int)(8*k),w,(int)(20*k)),ink,flags);
            TextRenderer.DrawText(g,Detail,secondary,new Rectangle(x,(int)(27*k),w,(int)(19*k)),Theme.Muted,flags);
        }
    }
}

sealed class RunningWindow : Form {
    readonly MainWindow main;
    readonly RunningTabs tabs;
    readonly FlowLayoutPanel strip=Theme.Flow(true),body=Theme.Flow(true);
    readonly ScrollSurface list;
    readonly Label hint=Theme.Label("Чтобы сменить ISO или сохранить параметры, сначала выключите машину.",10,Theme.Muted);
    readonly Label count=Theme.Label("",14,null,true),heading=Theme.Label("",20,null,true),
        status=Theme.Label("",11,Theme.Muted),notice=Theme.Label("",11,Theme.Link),
        context=Theme.Label("",11,Theme.Muted),networkTitle=Theme.Label("",14,null,true);
    readonly FlowLayoutPanel power=Theme.Flow(),network=Theme.Flow(true),links=Theme.Flow();
    readonly ScrollSurface scroll;
    readonly Dictionary<string,int> offsets=new Dictionary<string,int>();
    readonly ToolTip tips=Theme.ToolTip();
    string active,stripKey,layoutKey;
    int width;
    internal RunningWindow(MainWindow main,RunningTabs tabs){
        this.main=main;this.tabs=tabs;
        Text="Запущенные машины";Theme.Form(this,1160,748);
        MinimumSize=new Size(810,560);
        AutoScaleDimensions=new SizeF(96,96);
        var rail=new Panel{Dock=DockStyle.Left,Width=272,BackColor=Theme.Panel,Padding=new Padding(10,6,2,12)};
        count.Dock=DockStyle.Top;count.AutoSize=false;count.Height=54;count.TextAlign=ContentAlignment.MiddleLeft;
        count.Padding=new Padding(10,0,0,0);
        list=new ScrollSurface(strip){BackColor=Theme.Panel};
        strip.BackColor=Theme.Panel;strip.AccessibleName="Вкладки запущенных машин";
        var hide=ActionButton("Скрыть вкладку",()=>{tabs.Hide(tabs.Active);main.RunningSelection();},"dialog:close");
        hide.Dock=DockStyle.Bottom;hide.AutoSize=false;hide.Height=40;
        tips.SetToolTip(hide,"Ctrl+W · Машина останется запущенной");
        rail.Controls.Add(list);rail.Controls.Add(count);rail.Controls.Add(hide);
        var tools=Theme.Label("Инструменты",14,null,true);
        tools.Margin=new Padding(0,14,0,12);
        networkTitle.Margin=new Padding(0,12,0,4);
        heading.Margin=new Padding(0,0,0,10);
        status.Margin=new Padding(0,0,0,18);
        power.Margin=new Padding(0,0,0,8);
        network.BackColor=Theme.Bg;network.Padding=Padding.Empty;
        hint.Margin=new Padding(0,5,0,0);
        body.Controls.AddRange(new Control[]{context,heading,status,power,notice,networkTitle,network,tools,links,hint});
        scroll=new ScrollSurface(body){Padding=new Padding(16,16,4,12)};
        Controls.Add(scroll);Controls.Add(rail);
        scroll.Resize+=(s,e)=>Fit();Shown+=(s,e)=>Fit();
        DpiChanged+=(s,e)=>{stripKey=layoutKey=null;Fit();};
        strip.SizeChanged+=(s,e)=>{foreach(Control c in strip.Controls)c.Width=strip.Width;};
        FormClosed+=(s,e)=>{Clear(strip);Clear(power);Clear(network);Clear(links);};
        Disposed+=(s,e)=>tips.Dispose();
    }
    static PolarButton ActionButton(string text,Action action,string icon,bool primary=false){
        var b=(PolarButton)Theme.Button(text,action,primary);
        b.IconName=icon;b.Margin=new Padding(0,0,8,7);
        return b;
    }
    void Fit(){
        width=Math.Max(220,scroll.ClientSize.Width-scroll.Padding.Horizontal-scroll.ScrollBar.Width);
        foreach(Control c in new Control[]{context,heading,status,notice,power,network,links,hint})c.MaximumSize=new Size(width,0);
        network.MinimumSize=new Size(width,0);
        foreach(Control c in network.Controls)c.MaximumSize=new Size(Math.Max(180,width-network.Padding.Horizontal),0);
    }
    void ShowTab(Control c){
        if(c.Top<list.ScrollOffset)list.ScrollOffset=c.Top;
        else if(c.Bottom>list.ScrollOffset+list.ClientSize.Height)list.ScrollOffset=c.Bottom-list.ClientSize.Height;
    }
    static string Short(string text,int n){return text.Length<=n?text:text.Substring(0,n-1)+"…";}
    void Clear(Control parent){
        foreach(Control child in parent.Controls.Cast<Control>().ToArray()){
            Clear(child);tips.SetToolTip(child,null);
            var font=child is Label||child is PolarButton&&!(child is RunningMachineTab)?child.Font:null;
            child.Dispose();
            if(font!=null)font.Dispose();
        }
    }
    void SelectTab(string name){
        tabs.Active=name;main.RunningSelection();
        foreach(Control c in strip.Controls)if((string)c.Tag==name){c.Focus();ShowTab(c);break;}
    }
    protected override bool ProcessCmdKey(ref Message message,Keys keys){
        if((keys==(Keys.Control|Keys.Tab)||keys==(Keys.Control|Keys.Shift|Keys.Tab))&&tabs.Order.Count>0){
            int count=tabs.Order.Count;
            SelectTab(tabs.Order[(tabs.Order.IndexOf(active)+((keys&Keys.Shift)==0?1:-1)+count)%count]);return true;
        }
        if(keys==(Keys.Control|Keys.W)){tabs.Hide(active);main.RunningSelection();return true;}
        return base.ProcessCmdKey(ref message,keys);
    }
    void DrawTabs(){
        string key=String.Join("|",tabs.Order.Select(n=>n+":"+J.S(tabs.Rows[n],"label")+":"+J.S(tabs.Rows[n],"stand")));
        bool rebuild=stripKey!=key;
        if(rebuild){
            stripKey=key;strip.SuspendLayout();Clear(strip);
            count.Text="Машины   /   "+tabs.Order.Count;
            foreach(string name in tabs.Order){
                string id=name;object row=tabs.Rows[id];
                string text=J.S(row,"label",id);
                var tab=new RunningMachineTab{Text=text,Tag=id,AutoSize=false,Width=strip.Width,
                    Height=(int)Math.Round(56*DeviceDpi/96f),Margin=new Padding(0,0,0,3),
                    AccessibleRole=AccessibleRole.PageTab,AccessibleName=text+" · "+id+" · "+J.S(row,"stand")};
                tab.Click+=(s,e)=>SelectTab(id);
                tab.Enter+=(s,e)=>ShowTab(tab);
                tips.SetToolTip(tab,tab.AccessibleName);strip.Controls.Add(tab);
            }
            strip.ResumeLayout(true);list.PerformLayout();
        }
        foreach(RunningMachineTab tab in strip.Controls){
            string id=(string)tab.Tag;
            bool selected=id==active,paused=J.S(tabs.Rows[id],"state")=="paused",uncertain=tabs.Unknown.Contains(id);
            if(!rebuild&&tab.Selected==selected&&tab.Paused==paused&&tab.Uncertain==uncertain)continue;
            tab.Selected=selected;tab.Paused=paused;tab.Uncertain=uncertain;
            string suffix=id.Length>19?id.Substring(0,8)+"…"+id.Substring(id.Length-8):id;
            tab.Detail=(uncertain?"Нет связи":paused?"Пауза":"Работает")+"   ·   "+suffix;
            tab.AccessibleDescription=tab.Detail;
            tab.Invalidate();if(selected)ShowTab(tab);
        }
    }
    internal void Render(string summary){
        if(tabs.Active==null)return;
        bool changed=active!=tabs.Active;
        if(changed&&active!=null)offsets[active]=scroll.ScrollOffset;
        active=tabs.Active;DrawTabs();
        object row=tabs.Rows[active];
        bool uncertain=tabs.Unknown.Contains(active),pending=tabs.Busy.Contains(active);
        context.Text=J.S(row,"stand","Вне стенда")+"    /    "+active;
        heading.Text=J.S(row,"label",active);
        var uptime=TimeSpan.FromSeconds(J.N(row,"seconds"));
        status.Text=(uncertain?"Состояние неизвестно":Theme.State(J.S(row,"state")))+"     ·     "+
            (uptime.Days>0?uptime.Days+" д. ":"")+uptime.ToString(@"hh\:mm\:ss")+"     ·     "+
            J.S(row,"profile").ToUpperInvariant()+"     ·     "+(pending?"Выполняется команда":uncertain?"Ожидание сверки":"Управление доступно");
        status.ForeColor=uncertain||pending?Theme.Yellow:J.S(row,"state")=="paused"?Theme.Muted:Theme.Green;
        string note;tabs.Notes.TryGetValue(active,out note);
        notice.Text=String.Join("\n",new[]{summary,note,J.S(row,"problem")}.Where(t=>!String.IsNullOrEmpty(t)));
        notice.Visible=notice.Text.Length>0;
        power.Enabled=network.Enabled=!pending&&!uncertain;
        links.Enabled=!pending;
        if(!changed&&!J.B(row,"loaded")&&J.S(row,"problem")==""&&layoutKey!=null)return;
        var slots=J.A(J.V(row,"slots"));
        string key=J.S(row,"stand_id")+J.S(row,"revision")+active+J.S(row,"epoch")+J.S(row,"state")+J.S(row,"pending")+J.B(row,"loaded")+
            J.Json().Serialize(J.V(row,"cards"))+String.Join(",",slots.Select(t=>J.S(t,"saved")+J.Json().Serialize(J.V(t,"plan"))))+tabs.Retry.ContainsKey(active);
        if(layoutKey==key)return;
        layoutKey=key;body.SuspendLayout();Clear(power);Clear(network);Clear(links);
        networkTitle.Text="Сетевые адаптеры   /   "+J.A(J.V(row,"cards")).Length;
        DrawActions(row);DrawNetwork(row,slots);Fit();body.ResumeLayout(true);
        if(changed)scroll.ScrollOffset=offsets.ContainsKey(active)?offsets[active]:0;
    }
    [DllImport("user32.dll")]static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]static extern bool ShowWindowAsync(IntPtr window,int command);
    void ConsoleWindow(object row){
        try{
            using(var process=Process.GetProcessById(J.N(row,"pid"))){
                if(process.StartTime.ToUniversalTime().ToFileTimeUtc()!=J.L(row,"created")||process.HasExited)
                    throw new InvalidOperationException("Запуск изменился.");
                IntPtr handle=process.MainWindowHandle;
                if(handle==IntPtr.Zero)throw new InvalidOperationException("У QEMU нет окна. Проверь режим дисплея следующего запуска.");
                ShowWindowAsync(handle,9);
                if(!SetForegroundWindow(handle))throw new InvalidOperationException("Выбери окно QEMU в панели задач.");
            }
        }catch(Exception error){MessageBox.Show(this,error.Message,"Консоль · "+J.S(row,"id"));}
    }
    void DrawActions(object row){
        string name=J.S(row,"id");
        bool paused=J.S(row,"state")=="paused";
        power.Controls.Add(ActionButton("Открыть консоль",()=>ConsoleWindow(row),"monitor",true));
        power.Controls.Add(ActionButton(paused?"Продолжить":"Пауза",()=>ControlGuest(row,"toggle"),paused?"play":"pause"));
        power.Controls.Add(ActionButton("Перезагрузить",()=>ControlGuest(row,"reset"),null));
        power.Controls.Add(ActionButton("Выключить",()=>ControlGuest(row,"shutdown"),"power"));
        Button more=null;
        more=Theme.Button("Ещё",()=>{
            var menu=new ContextMenuStrip{Renderer=new NightMenuRenderer(),BackColor=Theme.Panel,ForeColor=Theme.Text};
            menu.Items.Add("Принудительно остановить QEMU…",null,(s,e)=>ControlGuest(row,"quit")).ForeColor=Theme.Red;
            menu.Closed+=(s,e)=>menu.Dispose();menu.Show(more,new Point(0,more.Height));
        });
        ((PolarButton)more).TrailingIcon="chevron-down";power.Controls.Add(more);
        string[] labels={"Снимки","Сменить ISO","События","Диагностика","Следующий запуск"};
        int index=0;
        foreach(string page in new[]{"snapshots","iso","events","doctor","settings"}){
            string dest=page;
            string icon=new[]{"layers","dialog:folder",null,"shield","sliders-horizontal"}[index];
            links.Controls.Add(ActionButton(labels[index++],()=>main.RunningPage(name,dest),icon));
        }

    }
    bool Confirm(string name,string text){
        return MessageBox.Show(this,name+"\n\n"+text,"Подтверждение",MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)==DialogResult.Yes;
    }
    void ControlGuest(object row,string action){
        string name=J.S(row,"id");
        if(action!="toggle"&&!Confirm(name,action=="shutdown"?"Запросить штатное выключение?":
            action=="reset"?"Жёстко перезагрузить ВМ? Несохранённые данные могут быть потеряны.":
            "Принудительно остановить QEMU? Несохранённые данные будут потеряны."))return;
        main.RunningAction(row,"Питание",()=>main.Backend.CallAsync("control",J.O("name",name,"action",action,
            "confirm",name,"vm_epoch",J.S(row,"epoch"),"expected_state",J.S(row,"state"))),
            result=>"QMP принял запрос. Фактическое состояние отображается после сверки.");
    }
    static Control Fact(string label,string value){
        var block=Theme.Flow(true);block.Margin=new Padding(0,0,24,4);
        block.MinimumSize=new Size(134,0);
        var title=Theme.Label(label,10,Theme.Muted);title.Margin=new Padding(0,0,0,5);
        var data=Theme.Label(value,11,null,true);data.MaximumSize=new Size(280,0);
        block.Controls.Add(title);block.Controls.Add(data);
        return block;
    }
    void DrawNetwork(object row,object[] slots){
        string name=J.S(row,"id");
        object retry;
        if(tabs.Retry.TryGetValue(name,out retry))
            network.Controls.Add(Theme.Button("Повторить только сохранение",()=>RepeatSave(row,retry)));
        if(J.S(row,"pending")!=""){
            string op=J.S(row,"pending");
            network.Controls.Add(Theme.Button("Сверить незавершённую операцию",()=>{
                if(Confirm(name,"Сверить устройство и освободить подтверждённо неиспользуемые ресурсы?"))
                    main.RunningAction(row,"Сверка",()=>main.Backend.CallAsync("stand_nic_recover",
                        J.O("id",J.S(row,"stand_id"),"operation_id",op,"confirm",op)),NicResult);
            }));
        }
        if(!J.B(row,"loaded")){
            network.Controls.Add(Theme.Label("Ожидание данных карты и коммутатора…",10,Theme.Muted));return;
        }
        var cards=J.A(J.V(row,"cards"));
        if(cards.Length==0)network.Controls.Add(Theme.Label("Нет явно заданных карт. Проверь параметры следующего запуска."));
        foreach(object card in cards){
            var line=Theme.Label(J.S(card,"id")+"    /    "+J.S(card,"label"),13,null,true);
            line.Margin=new Padding(0,12,0,6);network.Controls.Add(line);
            network.Controls.Add(Theme.Label(J.S(card,"model")+"     ·     MAC  "+J.S(card,"mac","авто"),10,Theme.Muted));
            var facts=Theme.Flow();
            facts.Margin=new Padding(0,8,0,6);
            facts.Controls.Add(Fact("Канал",J.V(card,"connected")==null?"Не проверен":J.B(card,"connected")?"Подтверждён":"Потерян"));
            facts.Controls.Add(Fact("Кабель",J.V(card,"cable")==null?"Не проверен":J.B(card,"cable")?"Подключён":"Отключён"));
            facts.Controls.Add(Fact("Аренда DHCP",J.S(card,"lease","Нет данных")));
            facts.Controls.Add(Fact("IP в госте",J.S(card,"guest","Не проверен")));
            network.Controls.Add(facts);
            foreach(Control block in facts.Controls)foreach(Control field in block.Controls)
                tips.SetToolTip(field,"Аренда DHCP не подтверждает адрес внутри гостя. Доступность не проверялась.");
            if(J.S(card,"saved")!="")network.Controls.Add(Theme.Label("Следующий запуск стенда · "+J.S(card,"saved")+
                (J.V(card,"saved_cable")==null?"":J.B(card,"saved_cable")?" · кабель подключён":" · кабель отключён"),10,Theme.Muted));
            var buttons=Theme.Flow();buttons.Margin=new Padding(0,6,0,8);
            if(J.B(card,"prepared")){
                if(J.S(card,"problem")!=""){
                    network.Controls.Add(Theme.Label(J.S(card,"problem")+" · повтор заблокирован",10,Theme.Yellow));
                    buttons.Controls.Add(Theme.Button("Сверить маршрут",()=>Route(row,card,"read")));
                }else{
                    buttons.Controls.Add(Theme.Button("Сменить сеть",()=>Route(row,card,"target")));
                    if(J.V(card,"cable")!=null)buttons.Controls.Add(Theme.Button(J.B(card,"cable")?"Отключить кабель":"Подключить кабель",()=>Route(row,card,"up")));
                }
            }else if(J.S(card,"slot")!=""&&J.V(card,"cable")!=null){
                buttons.Controls.Add(Theme.Button(J.B(card,"cable")?"Отключить кабель":"Подключить кабель",()=>SlotCable(row,card)));
            }else if(J.S(card,"slot")==""){
                network.Controls.Add(Theme.Label("Горячая смена требует нового запуска в стенде с TCG, VirtIO и уникальным MAC. Загрузочную карту меняй после выключения.",10,Theme.Muted));
            }
            if(J.S(card,"slot")!=""&&J.S(card,"problem")!="")network.Controls.Add(Theme.Label(J.S(card,"problem"),9,Theme.Yellow));
            if(J.S(card,"mac")!="")buttons.Controls.Add(Theme.Button("IP и DHCP",()=>Guest(row,card)));
            network.Controls.Add(buttons);
        }
        foreach(object slot in slots){
            bool remove=J.S(J.V(slot,"plan"),"action")=="remove";
            string caption=(remove?"Удалить ":"Добавить VirtIO · ")+J.S(slot,"mac")+" · "+J.S(J.V(slot,"plan"),"slot")+" / "+Short(J.S(slot,"network"),24);
            var slotAction=Theme.Button(caption,()=>Slot(row,slot,remove),false,remove);
            slotAction.Margin=new Padding(0,6,0,0);
            network.Controls.Add(slotAction);
        }
        if(slots.Length==0&&J.S(row,"pending")=="")network.Controls.Add(Theme.Label("Для новой карты нужен свободный порт PCIe и отдельный коммутатор стенда.",10,Theme.Muted));
    }
    int Duration(){
        using(var choose=new ChoiceDialog("Срок изменения",new[]{"До выключения","Сохранить для следующих запусков стенда"}))
            return choose.ShowDialog(this)==DialogResult.OK?choose.Selected:-1;
    }
    static string RouteResult(object result){
        return J.S(result,"label")+" · "+(J.B(result,"connected")?"маршрут подтверждён":"связь потеряна")+
            (J.S(result,"save_error")!=""?" · запись не выполнена: "+J.S(result,"save_error"):"")+
            ". Проверь IP в госте. При DHCP обнови аренду.";
    }
    void Route(object row,object card,string kind){
        var request=J.O("id",J.S(row,"stand_id"),"revision",J.N(row,"revision"),"endpoint",J.V(card,"endpoint"),
                        "vm_epoch",J.S(row,"epoch"));
        if(kind!="read"){
            foreach(string k in new[]{"run","epoch","operation","cable_epoch"})request[k]=J.V(card,k);
            string text;
            if(kind=="target"){
                ThemedSelector pick;
                using(var dialog=MainWindow.HotNetworkDialog(card,out pick)){
                    if(dialog.ShowDialog(this)!=DialogResult.OK||pick.SelectedIndex<0)return;
                    object target=J.A(J.V(card,"targets"))[pick.SelectedIndex];
                    request["target"]=J.S(target,"id");text="Переключить на "+J.S(target,"name")+"?";
                }
            }else{
                request["up"]=!J.B(card,"cable");
                text=J.B(card,"cable")?"Отключить кабель без удаления карты?":"Подключить кабель?";
            }
            int duration=Duration();if(duration<0)return;
            request["save"]=duration==1;
            bool external=J.S(request,"target",J.S(card,"choice"))=="external";
            request["allow_external"]=external;
            string rules=String.Join(", ",J.A(J.V(card,"rules")).Select(Convert.ToString));
            if(external)text+="\nВключается выход наружу. Пробросы localhost: "+(rules==""?"нет":rules)+". Несовместимых: "+J.N(card,"dropped")+".";
            else if(kind=="target")text+="\nПробросы NAT не будут активны.";
            if(!Confirm(J.S(row,"id")+" · "+J.S(card,"mac"),text+"\nМогут прерваться TCP/SSH и измениться подсеть. Проверь другой канал управления."))return;
        }
        main.RunningAction(row,"Маршрут "+J.S(card,"mac"),()=>main.Backend.CallAsync("stand_hot_network",request),RouteResult,
            result=>{
                if(J.S(result,"save_error")=="")return null;
                var only=new Dictionary<string,object>(request);
                only.Remove("up");only.Remove("target");only["save_only"]=true;
                foreach(string key in new[]{"operation","epoch","cable_epoch"})only[key]=J.V(result,key);
                return only;
            });
    }
    static string NicResult(object result){
        switch(J.S(result,"state")){
            case "attached":return "Устройство подключено. Проверь IP в госте.";
            case "detached":return "Карта удалена, порт свободен.";
            case "refused":return "Гость отказал, карта сохранена.";
            case "rejected":return "Отказ. "+J.S(result,"reason");
            default:return "Исход неизвестен. Нужна сверка.";
        }
    }
    void Slot(object row,object slot,bool remove){
        int duration=Duration();if(duration<0)return;
        string name=J.S(row,"id"),mac=J.S(slot,"mac");
        if(!Confirm(name+" · "+mac,J.S(slot,"warning")+"\nСеть "+J.S(slot,"network")+
            (remove?"\nПроверь, что остаётся канал управления.":"")+"\n"+(duration==1?"Изменить и следующий запуск стенда.":"Только до выключения.")))return;
        string token=J.S(slot,"operation_id");
        var request=J.O("operation_id",token,"plan",J.V(slot,"plan"));
        if(remove)request["confirm"]=mac;
        var save=J.O("id",J.S(row,"stand_id"),"vm_epoch",J.S(row,"epoch"),"operation_id",token,"confirm",mac);
        main.RunningAction(row,"Карта "+mac,async ()=>{
            Program.EnsureUiContext();
            object reply=await main.Backend.CallAsync(remove?"stand_nic_remove":"stand_nic_add",request);
            if(main.IsDisposed)return reply;
            if(duration==1&&J.S(reply,"state")==(remove?"detached":"attached")){
                try{await main.Backend.CallAsync("stand_save_slot",save);if(main.IsDisposed)return reply;J.D(reply)["saved"]=true;}
                catch(Exception error){J.D(reply)["save_error"]=error.Message;}
            }
            return reply;
        },reply=>NicResult(reply)+(J.B(reply,"saved")?" Следующий запуск сохранён.":J.S(reply,"save_error")==""?"":" Не записано: "+J.S(reply,"save_error")),
            reply=>J.S(reply,"save_error")==""?null:save);
    }
    void SlotCable(object row,object card){
        int duration=Duration();if(duration<0)return;
        string mac=J.S(card,"mac");
        if(!Confirm(J.S(row,"id")+" · "+mac,"Изменить кабель? Возможен разрыв сеанса."+
            (duration==1?" Карта с этим MAC и кабель сохранятся для следующего запуска стенда.":"")))return;
        var request=J.O("id",J.S(row,"stand_id"),"operation",J.S(card,"operation"),"confirm",mac,
            "run",J.S(card,"run"),"cable_epoch",J.L(card,"cable_epoch"),"vm_epoch",J.S(row,"epoch"),
            "save",duration==1,"up",!J.B(card,"cable"));
        main.RunningAction(row,"Кабель "+mac,()=>main.Backend.CallAsync("stand_slot_cable",request),RouteResult,
            reply=>{
                if(J.S(reply,"save_error")=="")return null;
                request["save_only"]=true;request["cable_epoch"]=J.L(reply,"cable_epoch");return request;
            });
    }
    void RepeatSave(object row,object request){
        string name=J.S(row,"id");
        bool route=J.B(request,"save_only");
        main.RunningAction(row,"Запись",()=>main.Backend.CallAsync(route?(J.V(request,"up")!=null?"stand_slot_cable":"stand_hot_network"):"stand_save_slot",request),
            reply=>{
                if(J.S(reply,"save_error")!="")return RouteResult(reply);
                if(tabs.Current(name,J.S(row,"epoch")))tabs.Retry.Remove(name);
                return "Настройки следующего запуска записаны.";
            });
    }
    void Guest(object row,object card){
        string mac=J.S(card,"mac");
        using(var dialog=new ChoiceDialog("IP · "+mac,new[]{"Проверить адрес через Guest Agent","Обновить DHCP только для этого MAC","Инструкции без агента"})){
            if(dialog.ShowDialog(this)!=DialogResult.OK)return;
            if(dialog.Selected==2){MessageBox.Show(this,Manual,"DHCP · "+mac);return;}
            bool renew=dialog.Selected==1;
            if(renew&&!Confirm(J.S(row,"id")+" · "+mac,"Запросить обновление только действующей DHCP-аренды? Возможен разрыв связи."))return;
            main.RunningAction(row,"IP "+mac,()=>main.Backend.CallAsync("guest_network",J.O("name",J.S(row,"id"),
                "vm_epoch",J.S(row,"epoch"),"mac",mac,"renew",renew,"confirm",renew?mac:"")),
                reply=>mac+" · "+J.S(reply,"message")+" · доступность не проверялась");
        }
    }
    const string Manual="Сначала сверь MAC и тип адреса. Статический IP не меняй. В Linux проверь ip -br link и ip -4 addr. Для интерфейса DHCP под systemd-networkd используй networkctl renew ИНТЕРФЕЙС. В Windows проверь ipconfig /all, затем ipconfig /renew \"ИМЯ АДАПТЕРА\". Проверь маршрут, DNS и HTTPS отдельно.";
}

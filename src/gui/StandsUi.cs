using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.IO;
using System.Windows.Forms;
using System.Threading.Tasks;

static class StandLaunchLayout {
    internal static Control Plan(object selectedStand,Action confirm,Action discard,
        out CheckBox standIncludeExisting,out Label notice,out ThemedEditor standPlanText,
        out Button standConfirmPlan,out Button standDiscardPlan){
        var page=new TableLayoutPanel{Dock=DockStyle.Fill,BackColor=Theme.Bg,ColumnCount=1,RowCount=5,Margin=Padding.Empty,Padding=Padding.Empty};
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));page.RowStyles.Add(new RowStyle(SizeType.AutoSize));page.RowStyles.Add(new RowStyle(SizeType.AutoSize));page.RowStyles.Add(new RowStyle(SizeType.Percent,100));page.RowStyles.Add(new RowStyle(SizeType.Absolute,50));
        var heading=Theme.Label("",10,Theme.Muted);heading.Visible=false;
        heading.Dock=DockStyle.Top;page.Controls.Add(heading,0,0);
        var includeBox=standIncludeExisting=new CheckBox{Text="Выключать и ранее запущенные VM",AutoSize=false,Size=new Size(340,32),Padding=new Padding(2,0,2,0),Margin=new Padding(0,0,0,8),Font=UiTypography.Make(10),ForeColor=Theme.Text,BackColor=Theme.Bg,Cursor=Cursors.Hand,Dock=DockStyle.None,Anchor=AnchorStyles.Top|AnchorStyles.Left,AccessibleName="Включить ранее работавшие машины в план выключения"};
        page.Controls.Add(includeBox,0,1);
        var standPlanNotice=notice=Theme.Label("",9,Theme.Muted);standPlanNotice.Dock=DockStyle.Top;standPlanNotice.Margin=new Padding(0,0,0,6);standPlanNotice.Visible=false;standPlanNotice.TextChanged+=(s,e)=>standPlanNotice.Visible=!String.IsNullOrWhiteSpace(standPlanNotice.Text);page.Controls.Add(standPlanNotice,0,2);
        var order=J.A(J.V(selectedStand,"order")).Select(Convert.ToString).ToArray();
        var switches=J.A(J.V(selectedStand,"switches")).Select(s=>J.S(s,"name")).Where(n=>!String.IsNullOrEmpty(n)).ToArray();
        var summary=new List<string>();
        summary.Add("Порядок запуска ("+order.Length+" VM): "+(order.Length>0?String.Join(" → ",order):"участники не выбраны"));
        if(switches.Length>0)summary.Add("Сети стенда: "+String.Join(", ",switches));
        summary.Add("");
        summary.Add("Выбери действие выше, чтобы сформировать пошаговый план перед выполнением.");
        standPlanText=Theme.Editor();standPlanText.Font=UiTypography.Make(10.5F);standPlanText.ReadOnly=true;standPlanText.Margin=new Padding(0,2,0,0);standPlanText.AccessibleName="Предпросмотр плана стенда";standPlanText.Dock=DockStyle.Fill;standPlanText.Text=String.Join("\r\n",summary);page.Controls.Add(standPlanText,0,3);
        var footerBar=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,BackColor=Theme.Bg,Margin=Padding.Empty,Padding=new Padding(0,8,0,0)};
        footerBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));footerBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footerBar.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        footerBar.Paint+=(s,e)=>{using(var pen=new Pen(Theme.Line))e.Graphics.DrawLine(pen,0,2,footerBar.Width,2);};
        var planHint=Theme.Label("Сначала выбери действие выше",9,Theme.Muted);planHint.Dock=DockStyle.Fill;planHint.AutoSize=false;planHint.TextAlign=ContentAlignment.MiddleLeft;
        var buttons=Theme.Flow();buttons.Dock=DockStyle.Fill;buttons.WrapContents=false;buttons.AutoSize=true;buttons.Margin=Padding.Empty;buttons.Padding=new Padding(8,0,0,0);
        var confirmBtn=standConfirmPlan=Theme.Button("Подтвердить план",confirm,true);confirmBtn.Enabled=false;confirmBtn.Margin=new Padding(8,0,0,0);
        var discardBtn=standDiscardPlan=Theme.Button("Отменить план",discard);discardBtn.Enabled=false;discardBtn.Margin=Padding.Empty;
        confirmBtn.EnabledChanged+=(s,e)=>{
            planHint.Text=confirmBtn.Enabled?"План готов — проверь шаги и подтверди выполнение":"Сначала выбери действие выше";
            planHint.ForeColor=confirmBtn.Enabled?Theme.Focus:Theme.Muted;
        };
        buttons.Controls.Add(discardBtn);buttons.Controls.Add(confirmBtn);
        footerBar.Controls.Add(planHint,0,0);footerBar.Controls.Add(buttons,1,0);
        page.Controls.Add(footerBar,0,4);
        page.SizeChanged+=(s,e)=>{int w=Math.Max(1,page.ClientSize.Width);heading.MaximumSize=standPlanNotice.MaximumSize=new Size(w,0);includeBox.Width=Math.Min(w,Math.Max(220,(int)Math.Round(360*(includeBox.DeviceDpi/96F))));};
        return page;
    }

    // The top grid owns its height. The plan uses the remaining space, with its toggle in row 1.
    internal static Panel Create(UniformActionGrid grid,Control plan){
        var host=new Panel{Dock=DockStyle.Fill,BackColor=Theme.Bg,Margin=Padding.Empty};
        grid.Dock=DockStyle.Top;
        plan.Dock=DockStyle.Fill;
        plan.Padding=new Padding(0,grid.Margin.Bottom,0,0);
        host.Controls.Add(plan);
        host.Controls.Add(grid);
        return host;
    }
}

sealed class StandNicDialog : Form {
    readonly Label message=Theme.Label("",10,Theme.Muted);
    readonly Button apply;
    readonly Button close;
    readonly ScrollSurface scroll;
    internal object Choice;
    internal Action Submit;
    internal StandNicDialog(object state){
        string action=J.S(state,"action");
        bool prepare=action=="prepare",remove=action=="remove",recover=action=="recover";
        AutoScaleMode=AutoScaleMode.Dpi;Font=MotionPaint.Font("Segoe UI",12);
        Theme.Attach(this);Text="Временная карта";ClientSize=new Size(680,430);MinimumSize=new Size(520,410);
        StartPosition=FormStartPosition.CenterParent;ShowInTaskbar=false;KeyPreview=true;
        var body=Theme.Flow(true);body.BackColor=Theme.Bg;
        var heading=Theme.Label("",12,null,true);
        var detail=Theme.Label("",10,Theme.Text);
        var selector=Theme.Combo();selector.Dock=DockStyle.None;selector.Margin=new Padding(0,0,0,12);
        selector.AccessibleName="Виртуальная машина и коммутатор";
        var options=J.A(J.V(state,"candidates"));
        scroll=new ScrollSurface(body);
        body.Controls.Add(heading);
        if(prepare){
            heading.Text="ВМ и дополнительная сеть";
            foreach(var pair in options)selector.Items.Add(J.S(pair,"vm")+"  →  "+J.S(pair,"network"));
            selector.SelectedIndexChanged+=(s,e)=>{
                if(selector.SelectedIndex<0)return;
                var pair=options[selector.SelectedIndex];
                Choice=J.V(pair,"choice");
                detail.Text=J.S(pair,"vm")+"  →  "+J.S(pair,"network")+"\r\nVirtIO · 1 слот PCIe (rp1)";
                if(scroll!=null)scroll.PerformLayout();
            };
            body.Controls.Add(selector);
            if(options.Length>0)selector.SelectedIndex=0;
            message.Text="План подготовит свободный слот и порт коммутатора на один запуск. После запуска открой «Временная карта» ещё раз, чтобы подключить адаптер.";
        }else if(action=="blocked"){
            heading.Text="Подключение недоступно";
            detail.Text=J.S(state,"reason");
            message.Text="Постоянные адаптеры редактируются в параметрах ВМ. Изменения применятся при следующем запуске.";
        }else{
            heading.Text=J.S(state,"vm")+"  →  "+J.S(state,"network");
            detail.Text="VirtIO · "+J.S(state,"slot")+(recover?"":" · MAC "+J.S(state,"mac"))+"\r\n"+(remove?"Карта подключена до выключения":recover?"Незавершённая операция":"Свободен 1 слот · только до выключения");
            if(remove)message.Text="Удаление уберёт устройство из гостевой ОС. Смена сети и отключение кабеля сохраняют устройство.\r\n"+J.S(state,"warning")+"\r\nУдалить устройство из работающей ВМ?";
            else if(recover)message.Text=(J.S(state,"phase")=="device_absent"?"Карта уже отключена. Осталась очистка.":"Исход операции требует сверки.")+" Будут проверены QEMU и владелец порта. Освободятся только подтверждённо неиспользуемые ресурсы. Повторной команды удаления не будет.";
            else message.Text="Основная карта сохранится. Для нового интерфейса может потребоваться запрос DHCP или ручная настройка IP в гостевой ОС. Следующий запуск останется без этой карты.";
        }
        body.Controls.Add(detail);body.Controls.Add(message);
        var buttons=Theme.Flow();
        close=Theme.Button("Закрыть",()=>Close());close.Margin=new Padding(0,2,8,2);buttons.Controls.Add(close);
        CancelButton=close;
        if(prepare||action=="add"||remove||recover){
            apply=Theme.Button(prepare?"Создать план":remove?"Удалить карту":recover?"Сверить и очистить":"Подключить карту",()=>{
                if(prepare){if(Choice!=null)DialogResult=DialogResult.OK;return;}
                if(Submit==null||!apply.Enabled)return;
                apply.Enabled=false;
                message.Text=(remove?"Ожидаю отключения карты в гостевой ОС…":recover?"Сверяю состояние карты и порта…":"Подключаю карту и проверяю QEMU…")+" Закрытие окна не отменит команду.";
                scroll.PerformLayout();
                Submit();
            },!remove,remove);
            apply.Margin=new Padding(0,2,8,2);
            if(prepare)AcceptButton=apply;
            buttons.Controls.Add(apply);
        }
        Theme.AuxiliaryDialog(this,scroll,buttons,"Временная карта",prepare?"Подготовка до запуска":"Адаптер работающей ВМ","СЕТЬ СТЕНДА");
        Action fit=()=>{
            int w=Math.Max(1,body.ClientSize.Width-body.Padding.Horizontal);
            if(selector.Width!=w)selector.Width=w;
            var max=new Size(w,0);
            if(heading.MaximumSize!=max)heading.MaximumSize=detail.MaximumSize=message.MaximumSize=max;
        };
        body.Resize+=(s,e)=>fit();
        scroll.Layout+=(s,e)=>fit();
        fit();
        Shown+=(s,e)=>{fit();scroll.PerformLayout();if(prepare)selector.Focus();else close.Focus();};
        KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Escape){e.SuppressKeyPress=true;Close();}};
    }
    internal void Complete(string text,bool success){
        if(IsDisposed||Disposing)return;
        message.Text=text;message.ForeColor=success?Theme.Green:Theme.Yellow;
        if(apply!=null)apply.Visible=false;
        scroll.PerformLayout();
        close.Focus();
    }
}

sealed partial class MainWindow {
    void OpenStandNic(object stand,StandNetworkEditorWindow editor,object slot=null){
        if(Busy||stand==null||Backend==null)return;
        Form owner=editor==null?(Form)this:editor;
        if(standPendingPlan!=null){MessageBox.Show(owner,"Сначала подтверди или отмени открытый план.");return;}
        string id=J.S(stand,"id");
        var query=J.O("id",id,"revision",J.N(stand,"revision"));
        if(slot!=null)query["select"]=slot;
        Run("Проверяю доступные слоты…",()=>Backend.Call("stand_nic_options",query),state=>{
            if(owner.IsDisposed||!owner.Visible||J.S(selectedStand,"id")!=id)return;
            if(J.S(state,"action")=="choose"){
                var choices=J.A(J.V(state,"choices"));
                using(var dialog=new ChoiceDialog("Слоты стенда",choices.Select(c=>J.S(c,"vm")+" · "+J.S(c,"slot")+" · "+J.S(c,"network")+(J.S(c,"state")=="attached"?" · подключена":" · свободно")).ToArray()))
                    if(dialog.ShowDialog(owner)==DialogResult.OK)OpenStandNic(stand,editor,choices[dialog.Selected]);
                return;
            }
            using(var form=new StandNicDialog(state)){
                form.Submit=()=>{
                    string action=J.S(state,"action"),op=J.S(state,"operation_id");
                    var request=J.O("operation_id",op,"plan",J.V(state,"plan"));
                    if(action=="remove")request["confirm"]=J.S(state,"mac");
                    if(action=="recover")request=J.O("id",id,"operation_id",op,"confirm",op);
                    string cmd=action=="remove"?"stand_nic_remove":action=="recover"?"stand_nic_recover":"stand_nic_add";
                    Action<string,bool> finish=(text,ok)=>{
                        if(!form.IsDisposed)form.Complete(text,ok);
                        else footer.Text=text;
                        if(editor!=null&&!editor.IsDisposed)editor.UpdateNic();
                        if(J.S(selectedStand,"id")==id){
                            RefreshNicCard(id);
                            if(standNetworkStatus!=null&&!standNetworkStatus.IsDisposed)standNetworkStatus.Text=text;
                        }
                    };
                    Run("Временная карта · ожидаю подтверждение…",()=>Backend.Call(cmd,request),result=>{
                        string outcome=J.S(result,"state");
                        if(outcome=="attached")finish("Карта подключена до выключения. Проверь IP и связь в гостевой ОС.",true);
                        else if(outcome=="detached")finish("Карта удалена. Порт свободен. Профиль следующего запуска сохранён.",true);
                        else if(outcome=="refused")finish("Карта осталась подключённой. Проверь состояние гостевой ОС.",false);
                        else if(outcome=="device_absent")finish("Устройство удалено из ВМ. Освобождение порта ещё не подтверждено. Открой «Временная карта» для сверки и очистки.",false);
                        else if(outcome=="rejected")finish("Подключение отклонено. "+J.S(result,"reason"),false);
                        else finish("Операция ожидает подтверждения. Открой «Временная карта» для сверки.",false);
                    },error=>finish(error.Message+" Открой «Временная карта» для сверки перед повтором.",false),false);
                };
                if(form.ShowDialog(owner)==DialogResult.OK&&form.Choice!=null){
                    if(editor!=null){editor.NicChoice=form.Choice;editor.Close();}
                    else PlanStand(id,"start",previewOnly:true,nic:form.Choice);
                }
            }
        });
    }
    static string MulticastText(object group){return "MCAST · "+J.S(group,"address")+":"+J.N(group,"port")+" · "+String.Join(", ",J.A(J.V(group,"members")).Select(end=>J.S(end,"vm")+" / "+J.S(end,"nic")));}
    static void EditMulticast(Form owner,List<object> groups,List<object> endpoints,Action refresh,int index,bool switched=false){
        object existing=index<0?null:groups[index];
        if(switched&&J.V(existing,"segments")!=null){
            MessageBox.Show(owner,"Изменяй сегменты и порты VLAN в окне «Сеть и соединения».");
            return;
        }
        using(var form=new MotionDialog()){
            Theme.Form(form,760,720);form.Text=switched?"Общая сеть · локальный коммутатор":"Общая multicast-сеть";
            var fields=Theme.Fields();fields.AutoSize=true;
            var bytes=Guid.NewGuid().ToByteArray();
            var address=Theme.Input(J.S(existing,"address","239.192."+bytes[0]+"."+bytes[1]));var port=Theme.Number(J.N(existing,"port",20000+bytes[2]*100+bytes[3]%100),1024,65535);var local=Theme.Input(J.S(existing,"localaddr"));
            var title=Theme.Input(J.S(existing,"name","Общая сеть"));if(switched)Theme.Row(fields,"Название сети",title,true);else{Theme.Row(fields,"Multicast-группа (239.x.x.x)",address);Theme.Row(fields,"Порт UDP",port);Theme.Row(fields,"IPv4 интерфейса хоста (пусто — выбор QEMU)",local,true);}
            var selected=new List<Tuple<object,CheckBox>>();
            var choices=endpoints.Concat(J.A(J.V(existing,"members")).Where(e=>!endpoints.Any(a=>J.S(a,"vm")==J.S(e,"vm")&&J.S(a,"nic")==J.S(e,"nic")))).ToArray();
            foreach(var end in choices){bool available=endpoints.Any(e=>J.S(e,"vm")==J.S(end,"vm")&&J.S(e,"nic")==J.S(end,"nic"));var check=new CheckBox{Text=J.S(end,"vm")+" / "+J.S(end,"nic")+(available?"":" · адаптер или VM отсутствует"),AutoSize=true,Enabled=available,ForeColor=Theme.Text,Checked=J.A(J.V(existing,"members")).Any(e=>J.S(e,"vm")==J.S(end,"vm")&&J.S(e,"nic")==J.S(end,"nic"))};selected.Add(Tuple.Create(end,check));Theme.Row(fields,"Участник",check,true);
                var main=owner as MainWindow;if(main!=null&&available){var adapters=J.A(J.V(J.V(main.Row(J.S(end,"vm")),"data"),"network_adapters"));var nic=adapters.FirstOrDefault(n=>J.S(n,"id")==J.S(end,"nic"));string nat=String.Join(", ",adapters.Where(n=>J.S(n,"type")=="user"&&J.S(n,"id")!=J.S(end,"nic")).Select(n=>J.S(n,"id")));Theme.Row(fields,"",Theme.Label("MAC: "+J.S(nic,"mac","не задан")+" · "+J.S(nic,"model")+" · "+J.S(nic,"type")+"\nДругие NAT-адаптеры: "+(nat.Length>0?nat:"нет"),10,Theme.Muted),true);}
            }
            Theme.Row(fields,"",Theme.Label(switched?"Выбери один адаптер каждой VM (минимум две машины). Остальные NAT-адаптеры сохранятся. IP/DHCP настраиваются в гостях. Коммутатор работает на loopback, отдельные сети разделены. Подключение QEMU не подтверждает связь внутри ОС.":"Выбери один адаптер каждой VM (минимум две машины). Для Интернета оставь отдельный NAT-адаптер. IP и DHCP настраиваются внутри гостей.\nГруппа и порт должны отличаться у независимых сетей. Multicast не шифруется; интерфейс хоста и firewall влияют на доступность. Проверка QMP не проверяет передачу пакетов.",10,Theme.Muted),true);
            var validation=Theme.Label("",10,Theme.Red);Theme.Row(fields,"",validation,true);
            var buttons=Theme.Flow();buttons.Controls.Add(Theme.Button("Применить",()=>{var members=selected.Where(p=>p.Item2.Checked).Select(p=>p.Item1).ToArray();if(selected.Any(p=>p.Item2.Checked&&!p.Item2.Enabled)){validation.Text="Есть отсутствующий адаптер. Исправь состав стенда перед сохранением.";return;}if(members.Length<2||members.Select(e=>J.S(e,"vm")).Distinct().Count()!=members.Length){validation.Text="Выбери минимум две VM, по одному адаптеру каждой.";return;}if(switched&&(title.Text.Trim().Length<1||title.Text.Trim().Length>120||title.Text.Any(Char.IsControl))){validation.Text="Название: от 1 до 120 символов без управляющих знаков.";return;}var value=J.O("id",existing==null?Guid.NewGuid().ToString("N"):J.S(existing,"id"),"address",address.Text.Trim(),"port",(int)port.Value,"localaddr",local.Text.Trim(),"members",members);if(switched)value=J.O("id",J.S(value,"id"),"name",title.Text.Trim(),"members",members);if(switched&&J.V(existing,"ipv4")!=null)value["ipv4"]=J.V(existing,"ipv4");if(index<0)groups.Add(value);else groups[index]=value;refresh();form.Close();},true));buttons.Controls.Add(Theme.Button("Отмена",form.Close));Theme.AuxiliaryDialog(form,new ScrollSurface(fields),buttons,switched?"Общая сеть · локальный коммутатор":"Общая сеть MCAST","До сохранения стенда параметры VM не меняются.");form.ShowDialog(owner);
        }
    }
    bool standMode;object selectedStand;List<object> stands=new List<object>();
    readonly HashSet<string> expandedStands=new HashSet<string>();
    readonly Panel standDetail=new Panel{Dock=DockStyle.Fill,BackColor=Theme.Bg};
    Label standLibraryTitle;Button standAdd;bool standLoading;string standError="";
    string normalSelectedVm,standSelectedVm,standSelectedParent;int machineScroll,standScroll;string restoreStand;object libraryPrefs;
    object standActivity;bool standActivityPending,standActivityFailed;string standActivityError="";
    readonly Dictionary<string,Button> standMemberButtons=new Dictionary<string,Button>();Label standPhase,standNetworkStatus,standPlanNotice;StandTopologyCanvas standGraph;
    readonly Dictionary<string,Label> standMemberStatusLabels=new Dictionary<string,Label>();
    WorkspaceTabs standTabs;ThemedEditor standPlanText;CheckBox standIncludeExisting;Button standConfirmPlan,standDiscardPlan;StandOperationPanel standOperationPanel;
    object standPendingPlan;string standPendingId,standPendingAction,standActiveOperationId,standActiveOperationStandId;bool standPendingForce;
    int standPlanTabIndex,standJournalTabIndex;
    int StandJobs;
    void LibraryPathSafe(string path){for(string p=Path.GetFullPath(path);!String.IsNullOrEmpty(p);p=Path.GetDirectoryName(p))if((File.Exists(p)||Directory.Exists(p))&&(File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new IOException("Настройки библиотеки через ссылки запрещены.");}
    void InitStands(WorkspaceSplit split,Panel header,Label title,Button add){
        standLibraryTitle=title;standAdd=add;
        var toggle=new LibraryModeSwitch{Text="Режим стендов",AccessibleName="Переключить машины и стенды"};libraryMode=toggle;
        header.Height=175;search.Top=100;
        toggle.CheckedChanged+=(s,e)=>{if(standMode)standScroll=libraryScroll.ScrollOffset;else machineScroll=libraryScroll.ScrollOffset;restoreStand=J.S(selectedStand,"id",restoreStand);if(standMode){standSelectedVm=selectedStand==null?selected:null;}else normalSelectedVm=selected;standMode=toggle.Checked;if(!standMode)selected=normalSelectedVm;selectedStand=null;standDetail.Visible=false;title.Text=standMode?"Мои стенды":"Мои машины";add.Text=standMode?"Создать стенд":"Новая машина";search.Placeholder=standMode?"Поиск стендов…":"Поиск машин…";if(standMode){selectedStand=stands.FirstOrDefault(item=>J.S(item,"id")==restoreStand);if(selectedStand!=null)ShowStand();LoadStands();RenderStands();libraryScroll.ScrollOffset=standScroll;}else{RenderCards();SelectVm(selected);libraryScroll.ScrollOffset=machineScroll;}};
        detail.Controls.Add(standDetail);standDetail.BringToFront();standDetail.Visible=false;
        add.Click+=(s,e)=>{if(standMode)EditStand(null);};
        split.Panel1.Resize+=(s,e)=>{int width=Math.Max(1,header.ClientSize.Width);if(width>=100){search.Width=width;add.Width=width;}searchButton.Left=Math.Max(96,header.ClientSize.Width-searchButton.Width-4);};
        split.AccessibleName="Изменяемая ширина библиотеки";
        split.TabStop=true;
        string prefs=Path.Combine(RootPath,"stand-library-ui.json");
        try{LibraryPathSafe(prefs);if(File.Exists(prefs)&&new FileInfo(prefs).Length<=65536)libraryPrefs=J.Json().DeserializeObject(File.ReadAllText(prefs));}catch(Exception error){standError="Не удалось прочитать настройки библиотеки: "+error.Message;}
        foreach(string id in J.A(J.V(libraryPrefs,"expanded")).Select(Convert.ToString))expandedStands.Add(id);
        restoreStand=J.S(libraryPrefs,"stand");
        selected=J.S(libraryPrefs,"machine",null);
        split.ConfigureWidth(()=>ClientSize.Width/layoutScale>=1300?265:ClientSize.Width/layoutScale<=1050?216:238,
            J.N(libraryPrefs,"width"),minimum:220,maximum:380);
        Shown+=(s,e)=>toggle.Checked=J.B(libraryPrefs,"stands");
        FormClosed+=(s,e)=>{if(demo)return;try{LibraryPathSafe(prefs);Directory.CreateDirectory(RootPath);string temp=prefs+"."+Guid.NewGuid().ToString("N")+".tmp";try{File.WriteAllText(temp,J.Json().Serialize(J.O("machine",selected,"width",split.PreferredWidth,"stands",standMode,"stand",J.S(selectedStand,"id",restoreStand),"expanded",expandedStands.ToArray())));if(File.Exists(prefs))File.Replace(temp,prefs,null);else File.Move(temp,prefs);}finally{if(File.Exists(temp))File.Delete(temp);}}catch(Exception error){MessageBox.Show("Не удалось сохранить ширину и режим библиотеки: "+error.Message,"QemuM");}};
    }
    void LoadStands(){
        if(Backend==null){standError="Для стендов нужна фоновая служба.";RenderStands();return;}
        if(standLoading||Busy)return;standLoading=true;
        Read("Читаю стенды…",()=>Backend.Call("stand_list"),value=>{standLoading=false;stands=J.A(J.V(value,"rows")).ToList();standError=String.Join("\n",J.A(J.V(value,"errors")).Select(x=>J.S(x,"file")+": "+J.S(x,"error")));if(!standMode)return;selectedStand=stands.FirstOrDefault(x=>J.S(x,"id")==J.S(selectedStand,"id",restoreStand));if(standSelectedVm!=null&&Row(standSelectedVm)!=null){selectedStand=null;standDetail.Visible=false;SelectVm(standSelectedVm);}else if(selectedStand!=null)ShowStand();else standDetail.Visible=false;RenderStands();libraryScroll.ScrollOffset=standScroll;},error=>{standLoading=false;standError=error.Message;RenderStands();});
    }
    void RenderStands(){
        if(!standMode)return;int offset=libraryScroll.ScrollOffset;
        var virtualCards=(VirtualLibraryPanel)cards;
        if(stands.Count>=64||stands.Sum(item=>1+(expandedStands.Contains(J.S(item,"id"))?J.A(J.V(item,"members")).Length:0))>=64){
            var models=new List<VirtualLibraryRow>();libraryCount.Text="Всего стендов: "+stands.Count;
            foreach(var stand in stands){var captured=stand;var members=J.A(J.V(stand,"members")).Select(Convert.ToString).ToArray();string id=J.S(stand,"id"),title=J.S(stand,"name"),key="stand/"+id;
                if((title+" "+String.Join(" ",members.Select(n=>n+" "+J.S(J.V(Row(n),"data"),"label",n)))).IndexOf(search.Text,StringComparison.OrdinalIgnoreCase)<0)continue;
                models.Add(new VirtualLibraryRow{Key=key,Version=title+"|"+J.N(stand,"revision")+"|"+expandedStands.Contains(id),Tag=captured,AccessibleName="Стенд: "+title,Margin=new Padding(0,0,0,8),EstimatedHeight=48,Measure=width=>virtualCards.StandHeight(StandLibraryText(captured),width,false),Create=()=>StandFolder(captured),Activate=()=>SelectStandFolder(captured),Expanded=()=>expandedStands.Contains(id),Expand=()=>{if(!expandedStands.Remove(id))expandedStands.Add(id);RenderStands();virtualCards.EnsureKeyVisible(key,false);}});
                if(expandedStands.Contains(id))for(int i=0;i<members.Length;i++){
                    string member=members[i],label=J.S(J.V(Row(member),"data"),"label",member)+(Row(member)==null?" · отсутствует":"");bool last=i==members.Length-1;
                    models.Add(new VirtualLibraryRow{Key="member/"+id+"/"+member,ParentKey=key,Version=label+"|"+last+"|"+J.N(stand,"revision"),Tag=null,AccessibleName="Машина "+label+", стенд "+title,Margin=new Padding(12,0,0,last?6:0),EstimatedHeight=40,Measure=width=>virtualCards.StandHeight(label,width,true),Create=()=>StandChild(member,captured,last),Activate=()=>SelectStandMember(member,captured)});
                }
            }
            if(models.Count==0)models.Add(new VirtualLibraryRow{Key="empty",Version=search.Text,AccessibleName="По запросу ничего не найдено",Margin=Padding.Empty,Measure=width=>80,Create=()=>Theme.Label("По запросу ничего не найдено. Измени поиск или очисти поле.",10,Theme.Muted)});
            if(!String.IsNullOrEmpty(standError))models.Add(new VirtualLibraryRow{Key="error",Version=standError,AccessibleName="Ошибка чтения стендов",Margin=Padding.Empty,Measure=width=>100,Create=()=>Theme.Label("Не удалось полностью прочитать стенды. "+standError,9,Theme.Red)});
            virtualCards.SelectedKey=standSelectedVm!=null?"member/"+standSelectedParent+"/"+standSelectedVm:"stand/"+J.S(selectedStand,"id");virtualCards.ViewportChanged=PaintStandStatus;virtualCards.SetRows(models);libraryScroll.ScrollOffset=offset;return;
        }
        virtualCards.ViewportChanged=null;virtualCards.DisableVirtual();
        libraryScroll.SuspendLayout();cards.SuspendLayout();foreach(Control child in cards.Controls.Cast<Control>().ToArray())child.Dispose();cards.Controls.Clear();libraryCount.Text="Всего стендов: "+stands.Count;
        foreach(var stand in stands){
            var members=J.A(J.V(stand,"members")).Select(Convert.ToString).ToArray();string id=J.S(stand,"id"),title=J.S(stand,"name");
            bool match=(title+" "+String.Join(" ",members.Select(n=>n+" "+J.S(J.V(Row(n),"data"),"label",n)))).IndexOf(search.Text,StringComparison.OrdinalIgnoreCase)>=0;if(!match)continue;
            StandFolderButton folder=StandFolder(stand);
            folder.Width=Math.Max(118,cards.Width-folder.Margin.Horizontal);folder.MaximumSize=new Size(folder.Width,0);folder.TextAlign=ContentAlignment.MiddleLeft;folder.AccessibleName="Стенд: "+title;cards.Controls.Add(folder);
            folder.Tag=stand;
            if(expandedStands.Contains(id))for(int index=0;index<members.Length;index++)cards.Controls.Add(StandChild(members[index],stand,index==members.Length-1));
        }
        if(cards.Controls.Count==0)cards.Controls.Add(Theme.Label(stands.Count==0&&standLoading?"Загружаем стенды…":stands.Count==0?"Стендов пока нет.\nНажми «Создать стенд».":"По запросу ничего не найдено. Измени поиск или очисти поле.",10,Theme.Muted));
        if(!String.IsNullOrEmpty(standError))cards.Controls.Add(Theme.Label("Не удалось полностью прочитать стенды. "+(stands.Count>0?"Показаны доступные записи. ":"")+"Нажми «Обновить библиотеку».\n"+standError,9,Theme.Red));
        cards.ResumeLayout();libraryScroll.ResumeLayout(true);libraryScroll.PerformLayout();libraryScroll.ScrollOffset=offset;
        PaintStandStatus();
    }
    string StandChildText(string id,string name){
        var row=Row(name);
        string label=J.S(J.V(row,"data"),"label",name);
        if(row==null)return label+" · отсутствует";
        if(selectedStand!=null&&J.S(selectedStand,"id")==id&&SlotCaption(name)!=""
            &&!stateReadFailed&&(DateTime.UtcNow-lastStateUtc).TotalSeconds<=10)return label+" · "+SlotCaption(name);
        return label;
    }
    string MemberState(string name){
        if(Row(name)==null)return "error";
        return demo||(!stateReadFailed&&lastStateUtc!=DateTime.MinValue&&(DateTime.UtcNow-lastStateUtc).TotalSeconds<=10)?State(name):"checking";
    }
    Button StandChild(string name,object stand,bool last){
        string title=J.S(stand,"name"),id=J.S(stand,"id");
        Action<Control> openMenu=Row(name)==null?(Action<Control>)null:anchor=>ShowVmCardMenu(name,anchor,stand);
        var child=new StandMemberButton(id,name,last,openMenu){Status=MemberState(name),Text=StandChildText(id,name),AccessibleName="Машина "+StandChildText(id,name)+", стенд "+title};
        child.Click+=(s,e)=>SelectStandMember(name,stand);
        child.Width=Math.Max(112,cards.Width-child.Margin.Horizontal);child.MaximumSize=new Size(child.Width,0);return child;
    }
    StandFolderButton StandFolder(object stand){string status;StandFolderButton folder=null;folder=new StandFolderButton(StandLibraryText(stand,out status),()=>SelectStandFolder(folder.Tag),()=>ToggleStandFolder(folder.Tag,folder),anchor=>ShowStandCardMenu(folder.Tag,anchor));folder.Status=status;folder.Tag=stand;folder.Expanded=expandedStands.Contains(J.S(stand,"id"));folder.AccessibleName="Стенд: "+J.S(stand,"name");return folder;}
    void ShowStandCardMenu(object stand,Control anchor){
        if(stand==null)return;
        string standId=J.S(stand,"id");
        ShowLibraryMenu(anchor,
            "Изменить состав и название…",(Action)(()=>{SelectStandFolder(stand);EditStand(stand);}),
            "Дублировать стенд",(Action)(()=>{SelectStandFolder(stand);DuplicateStand(stand);}),
            "Экспорт отчёта",(Action)(()=>{SelectStandFolder(stand);ExportStand(standId);}),
            "Удалить папку стенда",(Action)(()=>{SelectStandFolder(stand);RemoveStand(stand);}));
    }
    void SelectStandMember(string name,object stand){string id=J.S(stand,"id");standSelectedVm=name;standSelectedParent=restoreStand=id;selectedStand=null;standDetail.Visible=false;SelectVm(name);breadcrumb.Text="Стенды / "+J.S(stand,"name")+" / "+name;PaintStandStatus();}
    string StandLibraryText(object stand){string status;return StandLibraryText(stand,out status);}
    string StandLibraryText(object stand,out string status){
        var members=J.A(J.V(stand,"members")).Select(Convert.ToString).ToArray();int running=members.Count(n=>new[]{"running","paused","prelaunch"}.Contains(State(n)));bool fresh=demo||(!stateReadFailed&&lastStateUtc!=DateTime.MinValue&&(DateTime.UtcNow-lastStateUtc).TotalSeconds<=10);
        string aggregate=members.Length==0?"empty":!fresh?"unknown":members.Any(n=>new[]{"error","recovery-required"}.Contains(State(n)))?"error":members.Any(n=>!new[]{"running","paused","prelaunch","stopped"}.Contains(State(n)))?"unknown":running==members.Length?"running":running>0?"partial":"stopped";
        var activity=J.V(standActivity,J.S(stand,"id"));if(new[]{"starting","stopping","error","interrupted"}.Contains(J.S(activity,"state")))aggregate=J.S(activity,"state");
        status=aggregate=="empty"?"stopped":new[]{"partial","starting","stopping","unknown"}.Contains(aggregate)?"checking":
            aggregate=="running"&&members.Any(n=>State(n)!="running")?"paused":aggregate;
        return J.S(stand,"name")+"\n"+StandOperationWindow.StateName(aggregate)+" · "+(fresh?running.ToString():"?")+"/"+members.Length;
    }
    void SelectStandFolder(object stand){string id=J.S(stand,"id");bool changed=!Object.ReferenceEquals(selectedStand,stand)||!standDetail.Visible;standSelectedVm=null;standSelectedParent=null;selectedStand=stand;restoreStand=id;if(changed)ShowStand();PaintStandStatus();}
    void ToggleStandFolder(object stand,Button folder){
        string id=J.S(stand,"id");int offset=libraryScroll.ScrollOffset;
        var virtualCards=(VirtualLibraryPanel)cards;if(virtualCards.VirtualMode){if(!expandedStands.Remove(id))expandedStands.Add(id);RenderStands();virtualCards.EnsureKeyVisible("stand/"+id,false);return;}
        libraryScroll.SuspendLayout();cards.SuspendLayout();
        try{
            int position=cards.Controls.GetChildIndex(folder)+1;
            if(expandedStands.Remove(id)){
                while(position<cards.Controls.Count&&cards.Controls[position].AccessibleDescription=="stand-member"){var child=cards.Controls[position];cards.Controls.Remove(child);child.Dispose();}
            }else{
                expandedStands.Add(id);
                var members=J.A(J.V(stand,"members")).Select(Convert.ToString).ToArray();
                for(int index=0;index<members.Length;index++){var child=StandChild(members[index],stand,index==members.Length-1);cards.Controls.Add(child);cards.Controls.SetChildIndex(child,position++);}
            }
        }finally{cards.ResumeLayout();libraryScroll.ResumeLayout(true);libraryScroll.PerformLayout();libraryScroll.ScrollOffset=offset;}
        PaintStandStatus();
    }
    async void UpdateStandStatus(){
        PaintStandStatus();
        if(Backend==null||standActivityPending)return;standActivityPending=true;
        Program.EnsureUiContext();
        try{object value=await Backend.CallAsync("stand_activity",null,true);if(IsDisposed)return;standActivity=value;standActivityFailed=false;standActivityError="";StandJobs=J.D(value).Values.Count(v=>new[]{"starting","stopping"}.Contains(J.S(v,"state")));PaintStandStatus();}
        catch(Exception error){if(!IsDisposed){standActivity=null;standActivityFailed=true;standActivityError=error.Message;PaintStandStatus();}}finally{standActivityPending=false;}
    }
    void PaintStandStatus(){
        if(!standMode)return;libraryCount.Text="Всего стендов: "+stands.Count;
        var virtualCards=(VirtualLibraryPanel)cards;if(virtualCards.VirtualMode)virtualCards.SelectedKey=standSelectedVm!=null?"member/"+standSelectedParent+"/"+standSelectedVm:"stand/"+J.S(selectedStand,"id");
        libraryScroll.SuspendLayout();cards.SuspendLayout();
        try{
        foreach(var button in cards.Controls.OfType<Button>()){
            var stand=button.Tag;if(stand==null)continue;
            string status,id=J.S(stand,"id"),text=StandLibraryText(stand,out status);
            if(button.Text!=text){button.Text=text;if(virtualCards.VirtualMode)virtualCards.InvalidateMeasurement("stand/"+id);}var folder=button as StandFolderButton;if(folder!=null){folder.Expanded=expandedStands.Contains(id);folder.Status=status;}
            bool active=J.S(selectedStand,"id")==id||standSelectedParent==id;if(folder!=null)folder.NavigationSelected=active;button.ForeColor=active?Theme.OnSelected:Theme.Text;button.BackColor=active?Theme.Selected:Theme.Panel;
        }
        foreach(var member in cards.Controls.OfType<StandMemberButton>()){
            member.Status=MemberState(member.VmName);
            member.Selected=member.StandId==standSelectedParent&&member.VmName==standSelectedVm;
            string text=StandChildText(member.StandId,member.VmName);
            if(member.Text!=text){
                member.Text=text;
                if(virtualCards.VirtualMode)virtualCards.InvalidateMeasurement("member/"+member.StandId+"/"+member.VmName);
            }
        }
        }finally{cards.ResumeLayout();libraryScroll.ResumeLayout(true);}
        foreach(var entry in standMemberButtons)if(!entry.Value.IsDisposed){var row=Row(entry.Key);entry.Value.Text=J.S(J.V(row,"data"),"label",entry.Key)+(row==null?" · VM отсутствует":" · "+Theme.State(State(entry.Key)));}
        bool memberStatesFresh=demo||(!stateReadFailed&&lastStateUtc!=DateTime.MinValue&&(DateTime.UtcNow-lastStateUtc).TotalSeconds<=10);
        foreach(var entry in standMemberStatusLabels)if(!entry.Value.IsDisposed)entry.Value.Text=J.S(J.V(Row(entry.Key),"data"),"label",entry.Key)+"\n"+J.N(J.V(Row(entry.Key),"data"),"ram_mb")+" МБ · "+J.N(J.V(Row(entry.Key),"data"),"cores")+" CPU · "+(Row(entry.Key)==null?"VM отсутствует":memberStatesFresh?Theme.State(State(entry.Key))+(SlotCaption(entry.Key)!=""?" · "+SlotCaption(entry.Key):""):"Состояние не подтверждено");
        foreach(var pair in memberActions){if(pair.Value.IsDisposed)continue;string current=State(pair.Key);pair.Value.Text=current=="running"?"Открыть VM":current=="paused"?"Продолжить":"Запустить";pair.Value.Enabled=!Busy&&memberStatesFresh&&Row(pair.Key)!=null&&new[]{"stopped","error","paused","running"}.Contains(current);}
        if(standStage!=null&&!standStage.IsDisposed&&selectedStand!=null){var ids=J.A(J.V(selectedStand,"members")).Select(Convert.ToString).ToArray();standStateText.Text=!memberStatesFresh||ids.Any(n=>Row(n)==null)?"CHECKING":ids.Length==0?StandOperationWindow.StateName("empty"):ids.Any(n=>new[]{"error","recovery-required"}.Contains(State(n)))?"ERROR":ids.Any(n=>!new[]{"running","paused","stopped"}.Contains(State(n)))?"CHECKING":ids.All(n=>State(n)=="running")?"RUNNING":ids.All(n=>State(n)=="paused")?"PAUSED":ids.All(n=>State(n)=="stopped")?"STOPPED":"MIXED";standStage.Present(standStateText.Text,true);standStage.Context(J.S(selectedStand,"id"),ids.Sum(n=>(long)J.N(J.V(Row(n),"data"),"ram_mb"))+" МБ",ids.Sum(n=>J.N(J.V(Row(n),"data"),"cores")).ToString());}
        if(standInspector!=null&&!standInspector.IsDisposed&&selectedStand!=null){var names=J.A(J.V(selectedStand,"members")).Select(Convert.ToString);standInspector.Value("Работают",memberStatesFresh?names.Count(n=>State(n)=="running").ToString():"Не подтверждено");standInspector.Value("На паузе",memberStatesFresh?names.Count(n=>State(n)=="paused").ToString():"Не подтверждено");}
        if(standPhase!=null&&!standPhase.IsDisposed&&selectedStand!=null){var activity=J.V(standActivity,J.S(selectedStand,"id"));standPhase.Text=standActivityFailed?"Состояние операции не получено: "+standActivityError:String.IsNullOrEmpty(J.S(activity,"phase"))?"":J.S(activity,"phase")+" · "+J.S(activity,"current");if(!standActivityFailed&&String.IsNullOrEmpty(standPhase.Text)&&memberStatesFresh)standPhase.Text=hotCaption;
            standPhase.Visible=!String.IsNullOrWhiteSpace(standPhase.Text);standPhase.ForeColor=standActivityFailed?Theme.Red:Theme.Muted;}
    }
    readonly Dictionary<string,Button> memberActions=new Dictionary<string,Button>();
    ConfigurationInspector standInspector;StateStage standStage;Label standStateText;
    string shownStandSignature;
    void RetireStandControl(Control control){
        // A stand refresh can be re-entered while WinForms creates a native handle.
        // Dispose the detached surface once the UI thread finishes that message.
        EventHandler dispose=null;
        dispose=(sender,args)=>{
            Application.Idle-=dispose;Disposed-=dispose;
            if(!control.IsDisposed)control.Dispose();
        };
        Application.Idle+=dispose;
        Disposed+=dispose;
    }
    void ShowStand(){
        string signature=J.Json().Serialize(selectedStand)+J.Json().Serialize(rows);
        if(shownStandSignature==signature&&standDetail.Controls.Count>0){foreach(Control sibling in detail.Controls)sibling.Visible=Object.ReferenceEquals(sibling,standDetail);standDetail.BringToFront();RefreshNicCard(J.S(selectedStand,"id"));return;}
        shownStandSignature=signature;
        breadcrumb.Text="Stands / "+J.S(selectedStand,"name");
        memberActions.Clear();
        standMemberButtons.Clear();standMemberStatusLabels.Clear();
        var previousLayout=standDetail.Controls.Cast<Control>().ToArray();
        standDetail.Controls.Clear();
        foreach(var child in previousLayout)RetireStandControl(child);
        var stack=Theme.Flow(true);stack.Dock=DockStyle.Top;stack.Margin=Padding.Empty;
        var title=Theme.Label(J.S(selectedStand,"name"),18,null,true);title.Margin=new Padding(0,0,0,2);title.MaximumSize=new Size(Math.Max(260,detail.Width-80),0);stack.Controls.Add(title);
        string standDescription=J.S(selectedStand,"description");if(!String.IsNullOrWhiteSpace(standDescription)){var desc=Theme.Label(standDescription,10,Theme.Muted);desc.Margin=new Padding(0,0,0,2);desc.MaximumSize=new Size(Math.Max(260,detail.Width-80),0);stack.Controls.Add(desc);}
        var configure=Theme.Flow();configure.MaximumSize=new Size(Math.Max(260,detail.ClientSize.Width-80),0);
        configure.Controls.Add(Theme.Button("Сеть и соединения",()=>OpenNetworkWorkspace(selectedStand)));
        if(J.A(J.V(selectedStand,"switches")).Length>0)
            configure.Controls.Add(Theme.Button("Горячая сеть",OpenHotNetwork));
        configure.Controls.Add(Theme.Button("Временная карта",()=>OpenStandNic(selectedStand,null)));
        stack.Controls.Add(configure);
        string standId=J.S(selectedStand,"id");
        var operations=Theme.Flow();operations.MaximumSize=new Size(Math.Max(260,detail.ClientSize.Width-80),0);operations.Controls.Add(Theme.Button("Запустить / продолжить",()=>PlanStand(standId,"start"),true));
        operations.Controls.Add(Theme.Button("Выключить стенд",()=>PlanStand(standId,"stop")));
        operations.Controls.Add(Theme.Button("Остановить QEMU стенда",()=>PlanStand(standId,"stop",true),false,true));
        var operationStatusButton=Theme.Button("Состояние операции",()=>ReadStandOperation(standId));
        operationStatusButton.Margin=new Padding(0,16,0,16);
        Action reconcile=()=>{
            if(MessageBox.Show(this,"Сверить QMP, процессы и журнал? Автоматического запуска и выключения не будет.","Сверка стенда",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
            Run("Сверяю стенд…",()=>Backend.Call("stand_reconcile",J.O("id",standId,"revision",J.N(selectedStand,"revision"),"confirm",standId)),result=>{
                string issues=String.Join("\n",J.A(J.V(result,"issues")).Select(Convert.ToString));MessageBox.Show(this,String.IsNullOrEmpty(issues)?"Сверка выполнена. Можно сформировать новый план запуска/продолжения.":issues,"Сверка стенда");
            });
        };
        standPhase=Theme.Label("",10,Theme.Muted);standPhase.Visible=false;standPhase.MaximumSize=new Size(Math.Max(260,detail.ClientSize.Width-80),0);stack.Controls.Add(standPhase);
        var tabs=new WorkspaceTabs{Width=Math.Max(260,detail.ClientSize.Width-80),Height=365};standTabs=tabs;
        tabs.AddHelp(()=>{using(var faq=new FaqWindow("Стенды"))faq.ShowDialog(this);});
        standGraph=null;standNetworkStatus=null;
        var overview=Theme.Flow(true);overview.Dock=DockStyle.Fill;overview.AutoScroll=false;
        overview.Controls.Add(Theme.Label("Участники стенда",17,null,true));
        foreach(string member in J.A(J.V(selectedStand,"members")).Select(Convert.ToString)){
            string key=member;var data=J.V(Row(key),"data");var row=new BufferedPanel{Height=66,BackColor=Theme.Bg,Padding=new Padding(0,7,0,7),Margin=Padding.Empty};
            row.Paint+=(s,e)=>{using(var pen=new Pen(Theme.Line))e.Graphics.DrawLine(pen,0,row.Height-1,row.Width,row.Height-1);};
            var cells=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=1,BackColor=Theme.Bg,Margin=Padding.Empty};
            cells.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,42));cells.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));cells.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,120));
            var entry=Theme.Label(J.S(data,"label",key)+" · "+Theme.State(State(key)),10);entry.AutoSize=false;entry.AutoEllipsis=true;entry.Dock=DockStyle.Fill;entry.Margin=Padding.Empty;entry.TextAlign=ContentAlignment.MiddleLeft;entry.Cursor=Cursors.Hand;standMemberStatusLabels[key]=entry;
            Action openVm=()=>{standSelectedVm=key;standSelectedParent=restoreStand=standId;selectedStand=null;standDetail.Visible=false;SelectVm(key);PaintStandStatus();};entry.Click+=(s,e)=>openVm();
            var icon=new MachineIcon{Size=new Size(32,32),Anchor=AnchorStyles.None,SizeMode=PictureBoxSizeMode.Zoom};try{icon.Image=Visuals.Logo(Visuals.Resolve(Visuals.Choice(key),J.O("label",J.S(data,"label",key)),key));}catch{}
            var action=Theme.Button("Запустить",()=>{if(State(key)=="running"||State(key)=="paused")OpenRunning(key);else StartVm(key);});action.AutoSize=false;action.MinimumSize=Size.Empty;action.Size=new Size(110,36);action.Font=UiTypography.Points(9F);action.Padding=Padding.Empty;action.Margin=Padding.Empty;action.Anchor=AnchorStyles.None;memberActions[key]=action;
            cells.Controls.Add(icon,0,0);cells.Controls.Add(entry,1,0);cells.Controls.Add(action,2,0);row.Controls.Add(cells);
            overview.Controls.Add(row);overview.SizeChanged+=(s,e)=>row.Width=Math.Max(180,overview.ClientSize.Width-12);
        }
        overview.Controls.Add(operationStatusButton);
        standStateText=Theme.Label("STOPPED",28,null,true);standStateText.AutoSize=false;standStateText.TextAlign=ContentAlignment.MiddleCenter;
        var dockActions=Theme.Flow();dockActions.Controls.Add(Theme.Button("Запустить стенд",()=>PlanStand(standId,"start"),true));dockActions.Controls.Add(Theme.Button("Выключить",()=>PlanStand(standId,"stop")));
        standStage=new StateStage(standStateText,dockActions);
        standStage.Dock=DockStyle.None;standStage.Margin=new Padding(0,0,0,25);overview.Controls.Add(standStage);overview.Controls.SetChildIndex(standStage,0);
        var stage=standStage;Action arrangeStage=()=>{stage.Width=Math.Max(1,overview.ClientSize.Width);stage.Height=(int)((ClientSize.Width/layoutScale>=1300?435:ClientSize.Width/layoutScale<=1050?400:390)*layoutScale);};overview.SizeChanged+=(s,e)=>{if(!stage.IsDisposed)arrangeStage();};arrangeStage();
        tabs.Add("Обзор",new ScrollSurface(overview){Dock=DockStyle.Fill});
        var planPage=StandLaunchLayout.Plan(selectedStand,()=>ConfirmStandPlan(standId),DiscardStandPlan,
            out standIncludeExisting,out standPlanNotice,out standPlanText,out standConfirmPlan,out standDiscardPlan);
        operations.Controls.Add(Theme.Button("Просмотреть план запуска",()=>PlanStand(standId,"start",false,true)));
        operations.Controls.Add(Theme.Button("План выключения",()=>PlanStand(standId,"stop",false,true)));
        operations.Controls.Add(Theme.Button("Сверить состояние",reconcile));
        var operationGrid=new UniformActionGrid{Margin=new Padding(0,0,0,16)};foreach(Control button in operations.Controls.Cast<Control>().ToArray())operationGrid.Controls.Add(button);operations.Dispose();
        var launch=StandLaunchLayout.Create(operationGrid,planPage);
        standPlanTabIndex=1;tabs.Add("Запуск и план",launch);
        standJournalTabIndex=standPlanTabIndex+1;
        standOperationPanel=new StandOperationPanel(Backend,()=>ReadStandOperation(standId)){Dock=DockStyle.Fill};tabs.Add("Журнал",standOperationPanel);
        if(standActiveOperationStandId==standId&&!String.IsNullOrEmpty(standActiveOperationId))standOperationPanel.SetOperation(standActiveOperationId);
        if(standPendingId==standId&&standPendingPlan!=null)RenderStandPlan();
        tabs.SelectedIndex=standPendingId==standId&&standPendingPlan!=null?standPlanTabIndex:0;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,BackColor=Theme.Bg,Padding=new Padding(16)};
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        stack.Dock=DockStyle.Fill;standInspector=new ConfigurationInspector("Участники стенда");var membersForSummary=J.A(J.V(selectedStand,"members")).Select(Convert.ToString).ToArray();
        stack.Controls.Remove(configure);configure.MaximumSize=Size.Empty;standInspector.AddAction(configure);
        standInspector.Value("Машин",membersForSummary.Length.ToString());
        standInspector.Value("Память назначена",membersForSummary.Sum(n=>(long)J.N(J.V(Row(n),"data"),"ram_mb"))+" МБ");
        standInspector.Value("CPU назначено",membersForSummary.Sum(n=>J.N(J.V(Row(n),"data"),"cores"))+" CPU");
        standInspector.Value("Отсутствуют",membersForSummary.Count(n=>Row(n)==null).ToString());
        var header=new SelectionHeader(stack,standInspector){Dock=DockStyle.Fill};
        Action fitHeader=()=>{
            if(layout.IsDisposed||header.IsDisposed)return;
            int w=Math.Max(260,detail.ClientSize.Width-detail.Padding.Horizontal);
            int h=header.GetPreferredSize(new Size(w,0)).Height;
            if(Math.Abs(layout.RowStyles[0].Height-h)>1){layout.RowStyles[0].SizeType=SizeType.Absolute;layout.RowStyles[0].Height=h;}
        };
        layout.Padding=Padding.Empty;layout.RowStyles[0].SizeType=SizeType.Absolute;layout.Controls.Add(header,0,0);
        fitHeader();
        stack.SizeChanged+=(s,e)=>fitHeader();
        standPhase.VisibleChanged+=(s,e)=>fitHeader();
        detail.Resize+=(s,e)=>fitHeader();
        layout.Controls.Add(new InspectorWorkspace(tabs,null){Dock=DockStyle.Fill},0,1);tabs.Dock=DockStyle.None;
        RefreshNicCard(standId);
        standDetail.Controls.Add(layout);foreach(Control sibling in detail.Controls)sibling.Visible=Object.ReferenceEquals(sibling,standDetail);standDetail.BringToFront();
    }

    object currentHotRoute;
    string hotCaption="";
    static string RouteCaption(object state){
        if(state==null)return "";
        string choice=J.S(state,"choice");
        var target=J.A(J.V(state,"targets")).FirstOrDefault(t=>J.S(t,"id")==choice);
        if(J.B(state,"unknown")||target==null)return "Маршрут не подтверждён · открой горячую сеть для сверки";
        return J.S(J.V(state,"endpoint"),"nic")+" → "+J.S(target,"name")+
            (J.B(state,"connected")?" · проверь IP и обнови DHCP":" · канал отключён");
    }
    void PresentRoute(object state){
        currentHotRoute=state;
        hotCaption=RouteCaption(state);
        PaintStandStatus();
    }
    int nicSnapshot;
    string nicMember, nicCaption;
    readonly Dictionary<string,string> slotCaptions=new Dictionary<string,string>();
    string SlotCaption(string name){
        if(name==null||State(name)!="running")return "";
        return slotCaptions.ContainsKey(name)?slotCaptions[name]:nicMember==name?nicCaption:"";
    }
    void RefreshNicCard(string id){
        int seq=++nicSnapshot;
        nicMember=null;slotCaptions.Clear();
        PresentRoute(null);
        if(Backend==null||demo||!standMemberStatusLabels.Keys.Any(n=>State(n)=="running"))return;
        Task.Run(()=>{
            object value=null;
            try{value=Backend.Call("stand_overview",J.O("id",id));}
            catch(Exception error){Post(()=>{if(seq==nicSnapshot&&J.S(selectedStand,"id")==id)footer.Text="Состояние временной карты не подтверждено. "+error.Message;});return;}
            Post(()=>{
                if(seq!=nicSnapshot||J.S(selectedStand,"id")!=id)return;
                PresentRoute(J.V(value,"hot_route"));
                var nic=J.V(value,"nic_hotplug");
                nicMember=J.S(J.V(nic,"plan"),"vm_id");
                foreach(var group in J.A(J.V(value,"nic_slots")).GroupBy(c=>J.S(J.V(c,"plan"),"vm_id"))){
                    int attached=group.Sum(c=>J.A(J.V(c,"adapters")).Length);
                    slotCaptions[group.Key]=J.S(nic,"operation_id")!=""&&group.Key==nicMember?"Нужна сверка карты":
                        attached>0?"Доп. карт: "+attached:"Слот свободен";
                }
                nicCaption=J.S(nic,"state")=="attached"?"Карта до выключения":J.S(nic,"state")=="available"?"Слот свободен":"Нужна сверка карты";
                PaintStandStatus();
            });
        });
    }
    void OpenNetworkWorkspace(object existing,bool status=false){
        if(existing==null||Backend==null)return;
        if(DialogLaunch.Defer(this,()=>OpenNetworkWorkspace(existing,status)))return;
        var timing=NetworkOpenTiming.Start();
        if(timing!=null)timing.Mark("click");
        string id=J.S(existing,"id");var layout=new Dictionary<string,Point>();Guid parsed;
        if(Guid.TryParseExact(id,"N",out parsed))try{layout=StandDiagramLayout.Read(RootPath,id);}catch(Exception error){MessageBox.Show(this,"Расположение схемы не загружено: "+error.Message,"Сеть стенда",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        if(timing!=null)timing.Mark("placement_read");
        using(var editor=new StandNetworkEditorWindow(existing,Row,(window,draft)=>{
            if(Busy){window.SaveFailed(new InvalidOperationException("Дождись завершения текущей операции и повтори сохранение."));return;}
            Run("Проверяю и сохраняю сеть стенда…",()=>Backend.Call("stand_save",J.O("stand",draft,"revision",J.N(existing,"revision"))),result=>{
                window.SaveSucceeded();selectedStand=result;ShowStand();LoadStands();
            },error=>window.SaveFailed(error),false);
        },layout,value=>{StandDiagramLayout.Save(RootPath,id,value);if(standGraph!=null&&!standGraph.IsDisposed&&J.S(selectedStand,"id")==id)standGraph.SetPositions(value);},()=>Backend.Call("stand_overview",J.O("id",id)),status,timing,request=>Backend.Call("stand_move_vlan",request))){
            editor.ManageNic=()=>OpenStandNic(existing,editor);
            editor.ShowDialog(this);
            if(editor.LiveResult!=null){selectedStand=editor.LiveResult;ShowStand();LoadStands();}
            if(editor.NicChoice!=null)PlanStand(id,"start",previewOnly:true,nic:editor.NicChoice);
        }
    }
    void EditStandTopology(object existing){
        using(var form=new MotionDialog()){
            Theme.Form(form,850,800);form.Text="Соединения и запуск стенда";
            Dictionary<string,object> draft;
            // Use an independent JSON clone: cancellation never changes the selected stand.
            draft=J.Json().DeserializeObject(J.Json().Serialize(existing)) as Dictionary<string,object>;
            var order=J.A(J.V(existing,"order")).Select(Convert.ToString).ToList();
            var links=J.A(J.V(existing,"links")).ToList();
            var multicast=J.A(J.V(draft,"multicast")).ToList();var switches=J.A(J.V(draft,"switches")).ToList();
            var startup=J.V(existing,"startup") as Dictionary<string,object> ?? order.ToDictionary(n=>n,n=>(object)J.O("delay",0,"timeout",60,"ready","qmp"));
            var fields=Theme.Fields();fields.AutoSize=true;var list=new ThemedList{Height=150,MinimumSize=new Size(0,150)};foreach(var n in order)list.Items.Add(n);list.SelectedIndex=0;
            Theme.Row(fields,"Порядок запуска",list,true);
            var delay=Theme.Number(0,0,300);var timeout=Theme.Number(60,1,600);var ready=Theme.Combo("Процесс создан + проверка QMP","QMP готов (не ОС)","TCP-сервис на этом компьютере");var tcpPort=Theme.Number(2222,1024,65535);
            int previous=-1;
            Action store=()=>{if(previous>=0){var value=J.O("delay",(int)delay.Value,"timeout",(int)timeout.Value,"ready",ready.SelectedIndex==0?"process":ready.SelectedIndex==1?"qmp":"tcp");if(ready.SelectedIndex==2)value["tcp_port"]=(int)tcpPort.Value;startup[order[previous]]=value;}};
            Action load=()=>{previous=list.SelectedIndex;if(previous<0)return;var step=startup[order[previous]];delay.Value=J.N(step,"delay");timeout.Value=J.N(step,"timeout",60);ready.SelectedIndex=J.S(step,"ready")=="process"?0:J.S(step,"ready")=="tcp"?2:1;tcpPort.Value=J.N(step,"tcp_port",2222);};
            list.SelectedIndexChanged+=(s,e)=>{try{store();load();}catch(Exception error){MessageBox.Show(form,error.Message);}};load();
            var moves=Theme.Flow();foreach(int delta in new[]{-1,1}){int d=delta;moves.Controls.Add(Theme.Button(d<0?"Выше":"Ниже",()=>{store();int i=list.SelectedIndex,j=i+d;if(i<0||j<0||j>=order.Count)return;var n=order[i];order.RemoveAt(i);order.Insert(j,n);previous=-1;list.Items.Clear();foreach(var value in order)list.Items.Add(value);list.SelectedIndex=j;load();}));}Theme.Row(fields,"",moves,true);
            Theme.Row(fields,"Задержка перед запуском, секунд",delay);Theme.Row(fields,"Тайм-аут готовности, секунд",timeout);Theme.Row(fields,"Условие готовности",ready,true);
            Theme.Row(fields,"Локальный TCP-порт сервиса (только для TCP-проверки)",tcpPort,true);
            var endpoints=new List<object>();
            foreach(var n in order)foreach(var nic in J.A(J.V(J.V(Row(n),"data"),"network_adapters")))endpoints.Add(J.O("vm",n,"nic",J.S(nic,"id")));
            var switchList=new ThemedList{Height=130};Action refreshSwitches=()=>{switchList.Items.Clear();foreach(var group in switches)switchList.Items.Add(J.S(group,"name")+" · "+String.Join(", ",J.A(J.V(group,"members")).Select(end=>J.S(end,"vm")+" / "+J.S(end,"nic"))));};refreshSwitches();Theme.Row(fields,"Общие сети · локальный коммутатор",switchList,true);
            var switchButtons=Theme.Flow();switchButtons.Controls.Add(Theme.Button("Добавить общую сеть",()=>EditMulticast(form,switches,endpoints,refreshSwitches,-1,true)));switchButtons.Controls.Add(Theme.Button("Изменить общую сеть",()=>{if(switchList.SelectedIndex>=0)EditMulticast(form,switches,endpoints,refreshSwitches,switchList.SelectedIndex,true);}));switchButtons.Controls.Add(Theme.Button("Удалить общую сеть",()=>{if(switchList.SelectedIndex>=0){switches.RemoveAt(switchList.SelectedIndex);refreshSwitches();}}));Theme.Row(fields,"",switchButtons,true);
            var groupList=new ThemedList{Height=130};Action refreshGroups=()=>{groupList.Items.Clear();foreach(var group in multicast)groupList.Items.Add(MulticastText(group));};refreshGroups();Theme.Row(fields,"Общие сети MCAST (без слушателя)",groupList,true);
            var groupButtons=Theme.Flow();groupButtons.Controls.Add(Theme.Button("Добавить MCAST",()=>EditMulticast(form,multicast,endpoints,refreshGroups,-1)));groupButtons.Controls.Add(Theme.Button("Изменить MCAST",()=>{if(groupList.SelectedIndex>=0)EditMulticast(form,multicast,endpoints,refreshGroups,groupList.SelectedIndex);}));groupButtons.Controls.Add(Theme.Button("Удалить MCAST",()=>{if(groupList.SelectedIndex>=0){multicast.RemoveAt(groupList.SelectedIndex);refreshGroups();}}));Theme.Row(fields,"",groupButtons,true);
            var listen=Theme.Combo();var connect=Theme.Combo();foreach(var end in endpoints){string text=J.S(end,"vm")+" / "+J.S(end,"nic");listen.Items.Add(text);connect.Items.Add(text);}if(endpoints.Count>0)listen.SelectedIndex=connect.SelectedIndex=0;
            Theme.Row(fields,"Слушатель (запускается первым)",listen);Theme.Row(fields,"Подключаемый участник",connect);
            var linkList=new ThemedList{Height=120};Action refresh=()=>{linkList.Items.Clear();foreach(var link in links)linkList.Items.Add(J.S(J.V(link,"listen"),"vm")+" / "+J.S(J.V(link,"listen"),"nic")+" → "+J.S(J.V(link,"connect"),"vm")+" / "+J.S(J.V(link,"connect"),"nic"));};refresh();Theme.Row(fields,"Внутренние соединения",linkList,true);
            linkList.SelectedIndexChanged+=(s,e)=>{int i=linkList.SelectedIndex;if(i<0)return;var a=J.V(links[i],"listen");var b=J.V(links[i],"connect");listen.SelectedIndex=endpoints.FindIndex(end=>J.S(end,"vm")==J.S(a,"vm")&&J.S(end,"nic")==J.S(a,"nic"));connect.SelectedIndex=endpoints.FindIndex(end=>J.S(end,"vm")==J.S(b,"vm")&&J.S(end,"nic")==J.S(b,"nic"));};
            var linkButtons=Theme.Flow();linkButtons.Controls.Add(Theme.Button("Добавить связь",()=>{if(listen.SelectedIndex<0||connect.SelectedIndex<0)return;links.Add(J.O("id",Guid.NewGuid().ToString("N"),"listen",endpoints[listen.SelectedIndex],"connect",endpoints[connect.SelectedIndex]));refresh();}));linkButtons.Controls.Add(Theme.Button("Удалить связь",()=>{int i=linkList.SelectedIndex;if(i>=0&&MessageBox.Show(form,"Удалить выбранную связь? Изменение вступит в силу после сохранения.","Соединение",MessageBoxButtons.YesNo)==DialogResult.Yes){links.RemoveAt(i);refresh();}}));Theme.Row(fields,"",linkButtons,true);
            linkButtons.Controls.Add(Theme.Button("Изменить связь",()=>{int i=linkList.SelectedIndex;if(i<0||listen.SelectedIndex<0||connect.SelectedIndex<0)return;links[i]=J.O("id",J.S(links[i],"id"),"listen",endpoints[listen.SelectedIndex],"connect",endpoints[connect.SelectedIndex]);refresh();}));
            Theme.Row(fields,"",Theme.Label("Выбранный адаптер на время запуска переводится во внутреннюю связь вместо прежней сети.\nДля внешнего NAT и проброса портов оставь отдельный адаптер. JSON одиночной VM не меняется.\nIP/DHCP внутри гостей настраиваются вручную. QMP готов подтверждает QEMU, а не загрузку ОС.\nTCP проверяет 127.0.0.1: нужен доступный сервис или явный проброс порта. Guest Agent не нужен.\nПроверка не выполняет команды внутри гостя и не хранит пароли.",10,Theme.Muted),true);
            var buttons=Theme.Flow();buttons.Controls.Add(Theme.Button("Сохранить",()=>{try{store();draft["schema_version"]=J.N(draft,"schema_version")==6?6:switches.Any(group=>J.V(group,"segments")!=null)?5:4;draft["multicast"]=multicast.ToArray();draft["switches"]=switches.ToArray();draft["order"]=order.ToArray();draft["links"]=links.ToArray();draft["startup"]=startup;if(MessageBox.Show(form,"Сохранить порядок и "+links.Count+" соединений? Настройки отдельных VM не меняются.","План изменений",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;form.RunWrite(this,"Сохраняю топологию…",()=>Backend.Call("stand_save",J.O("stand",draft,"revision",J.N(existing,"revision"))),result=>{form.Close();selectedStand=result;ShowStand();LoadStands();});}catch(Exception error){MessageBox.Show(form,error.Message);}},true));buttons.Controls.Add(Theme.Button("Отмена",form.Close));Theme.AuxiliaryDialog(form,new ScrollSurface(fields),buttons,"Соединения и порядок","Изменения применяются только после сохранения.");form.ShowDialog(this);
        }
    }
    void EditStand(object existing){
        if(Backend==null)return;
        if(DialogLaunch.Defer(this,()=>EditStand(existing)))return;
        using(var form=new MotionDialog()){
            int memberRows=rows.Count+J.A(J.V(existing,"members")).Select(Convert.ToString).Count(key=>Row(key)==null);Theme.Form(form,700,Math.Min(850,Math.Max(680,380+memberRows*66)));form.Text=existing==null?"Новый стенд":"Параметры стенда";
            var stack=Theme.Flow(true);stack.Dock=DockStyle.Top;stack.Padding=Padding.Empty;
            var name=Theme.Input(J.S(existing,"name"));var description=Theme.Input(J.S(existing,"description"));
            stack.Controls.Add(Theme.Label("Название стенда",11,Theme.Muted));stack.Controls.Add(name);name.Width=540;
            stack.Controls.Add(Theme.Label("Описание",10,Theme.Muted));stack.Controls.Add(description);description.Width=540;
            var membersHeading=Theme.Label("Участники стенда",11,null,true);stack.Controls.Add(membersHeading);
            var checks=new Dictionary<string,CheckBox>();var members=J.A(J.V(existing,"members")).Select(Convert.ToString).ToArray();
            Action<CheckBox,object> memberChoice=(model,row)=>{
                var line=new BufferedPanel{Width=638,Height=66,Margin=Padding.Empty};model.Visible=false;line.Controls.Add(model);
                var title=Theme.Label(model.Text,12,null,true);title.AutoSize=false;title.AutoEllipsis=true;title.TextAlign=ContentAlignment.MiddleLeft;line.Controls.Add(title);
                object data=J.V(row,"data");string resources=row==null?"VM отсутствует":J.N(data,"ram_mb")+" MB · "+J.N(data,"cores")+" ядер CPU";
                var detail=Theme.Label(resources,10,Theme.Muted);detail.Font=MotionPaint.Font("Courier New",10);detail.AutoSize=false;detail.AutoEllipsis=true;detail.TextAlign=ContentAlignment.MiddleLeft;line.Controls.Add(detail);
                var toggle=(PolarButton)Theme.Button("",()=>model.Checked=!model.Checked);toggle.AutoSize=false;toggle.Size=new Size(90,36);toggle.Padding=Padding.Empty;line.Controls.Add(toggle);
                Action update=()=>{toggle.Text=model.Checked?"Включена":"Включить";toggle.BackColor=model.Checked?Theme.Selected:Theme.ButtonFill;toggle.ForeColor=model.Checked?Theme.OnSelected:Theme.Text;toggle.AccessibleName=model.Text+" / "+toggle.Text;toggle.Invalidate();};model.CheckedChanged+=(s,e)=>update();update();
                Action fitMember=()=>{
                    toggle.Location=new Point(Math.Max(0,line.Width-toggle.Width),Math.Max(0,(line.Height-toggle.Height)/2));
                    int w=Math.Max(1,toggle.Left-line.Height/5),h=Math.Max(1,line.Height/3);
                    title.SetBounds(0,line.Height/2-h,w,h);detail.SetBounds(0,line.Height/2,w,h);
                };
                line.SizeChanged+=(s,e)=>fitMember();toggle.SizeChanged+=(s,e)=>fitMember();fitMember();
                line.Paint+=(s,e)=>{using(var pen=new Pen(Theme.Line))e.Graphics.DrawLine(pen,0,line.Height-1,line.Width,line.Height-1);};stack.Controls.Add(line);
            };
            foreach(var row in rows){string key=J.S(row,"name");var c=new CheckBox{Text=J.S(J.V(row,"data"),"label",key),Checked=members.Contains(key),AutoSize=true,ForeColor=Theme.Text,MaximumSize=new Size(540,0)};checks[key]=c;memberChoice(c,row);}
            foreach(string missing in members.Where(key=>!checks.ContainsKey(key))){var c=new CheckBox{Text=missing+" · VM отсутствует",Checked=true,AutoSize=true,ForeColor=Theme.Yellow,MaximumSize=new Size(540,0)};checks[missing]=c;memberChoice(c,null);}
            Action updateCount=()=>membersHeading.Text="Участники стенда · выбрано: "+checks.Values.Count(c=>c.Checked);foreach(var check in checks.Values)check.CheckedChanged+=(s,e)=>updateCount();updateCount();
            var buttons=Theme.Flow();buttons.Dock=DockStyle.Bottom;buttons.Padding=Theme.ContentInset;
            var save=Theme.Button("Сохранить стенд",()=>{},true);buttons.Controls.Add(Theme.Button("Отмена",()=>form.Close()));buttons.Controls.Add(save);
            string originalName=name.Text,originalDescription=description.Text;bool saved=false;
            bool saving=false;form.FormClosing+=(s,e)=>{if(saving){e.Cancel=true;return;}bool changed=name.Text!=originalName||description.Text!=originalDescription||checks.Any(pair=>pair.Value.Checked!=members.Contains(pair.Key));if(!saved&&changed&&!Program.TestMode&&MessageBox.Show(form,"Закрыть без сохранения изменений?","Несохранённый стенд",MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes)e.Cancel=true;};
            save.Click+=(s,e)=>{
                var chosen=members.Where(n=>checks.ContainsKey(n)&&checks[n].Checked).Concat(checks.Where(p=>p.Value.Checked&&!members.Contains(p.Key)).Select(p=>p.Key)).ToArray();
                if(String.IsNullOrWhiteSpace(name.Text)||chosen.Length==0){MessageBox.Show(form,"Введи название и выбери хотя бы одну VM.");return;}
                var links=J.A(J.V(existing,"links"));
                var keptLinks=links.Where(link=>chosen.Contains(J.S(J.V(link,"listen"),"vm"))&&chosen.Contains(J.S(J.V(link,"connect"),"vm"))).ToArray();
                int removedLinks=links.Length-keptLinks.Length;
                var changedNetworks=J.A(J.V(existing,"multicast")).Concat(J.A(J.V(existing,"switches"))).Where(g=>J.A(J.V(g,"members")).Any(end=>!chosen.Contains(J.S(end,"vm")))).ToArray();int changedGroups=changedNetworks.Length;string removedEndpoints=String.Join("\n",changedNetworks.Select(g=>J.S(g,"name",J.S(g,"address","Сеть"))+": "+String.Join(", ",J.A(J.V(g,"members")).Where(end=>!chosen.Contains(J.S(end,"vm"))).Select(end=>J.S(end,"vm")+" / "+J.S(end,"nic")))));
                if(changedGroups>0&&MessageBox.Show(form,"Изменятся общие сети: "+changedGroups+".\n"+removedEndpoints+"\nСети с менее чем двумя участниками будут удалены. Продолжить?","Состав сетей",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
                if(removedLinks>0&&MessageBox.Show(form,"Исключение участников удалит связанных соединений: "+removedLinks+". Продолжить?","План изменения связей",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
                var removed=members.Where(n=>!chosen.Contains(n)).ToArray();
                if(removed.Length>0&&MessageBox.Show(form,"Убрать из стенда: "+String.Join(", ",removed)+"? VM и её файлы сохранятся.","Состав стенда",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
                var order=J.A(J.V(existing,"order")).Select(Convert.ToString).Where(chosen.Contains).Concat(chosen.Where(n=>!J.A(J.V(existing,"order")).Select(Convert.ToString).Contains(n))).ToArray();
                var draft=J.O("schema_version",1,"id",existing==null?Guid.NewGuid().ToString("N"):J.S(existing,"id"),"revision",J.N(existing,"revision"),"name",name.Text,"description",description.Text,"members",chosen,"order",order,"links",new object[0]);
                if(J.N(existing,"schema_version")>=2){draft["schema_version"]=2;draft["links"]=keptLinks;draft["startup"]=chosen.ToDictionary(n=>n,n=>J.V(J.V(existing,"startup"),n)??J.O("delay",0,"timeout",60,"ready","qmp"));}
                if(J.N(existing,"schema_version")>=3){draft["schema_version"]=3;draft["multicast"]=J.A(J.V(existing,"multicast")).Select(g=>{var copy=new Dictionary<string,object>(J.D(g));copy["members"]=J.A(J.V(g,"members")).Where(end=>chosen.Contains(J.S(end,"vm"))).ToArray();return (object)copy;}).Where(g=>J.A(J.V(g,"members")).Length>=2).ToArray();}
                if(J.N(existing,"schema_version")>=4){draft["schema_version"]=J.N(existing,"schema_version");draft["switches"]=J.A(J.V(existing,"switches")).Select(g=>{var copy=new Dictionary<string,object>(J.D(g));copy["members"]=J.A(J.V(g,"members")).Where(end=>chosen.Contains(J.S(end,"vm"))).ToArray();return (object)copy;}).Where(g=>J.A(J.V(g,"members")).Length>=2).ToArray();}
                if(Busy)return;saving=true;save.Enabled=false;
                Run("Сохраняю стенд…",()=>Backend.Call("stand_save",J.O("stand",draft,"revision",J.N(existing,"revision"))),result=>{saving=false;saved=true;form.Close();selectedStand=result;ShowStand();LoadStands();},error=>{saving=false;save.Enabled=true;});
            };
            var scroll=new ScrollSurface(stack){Dock=DockStyle.Fill};scroll.SizeChanged+=(s,e)=>{int width=Math.Max(120,scroll.ClientSize.Width-scroll.Padding.Horizontal-18);name.Width=description.Width=width;foreach(var line in stack.Controls.OfType<BufferedPanel>())line.Width=width;};Theme.AuxiliaryDialog(form,scroll,buttons,"Параметры стенда",J.S(existing,"name","Новый стенд"),"ПАРАМЕТРЫ СТЕНДА");form.ShowDialog(this);
        }
    }
    void RenderStandPlan(){
        if(standPlanText==null||standPlanText.IsDisposed||standPendingPlan==null||standPendingId!=J.S(selectedStand,"id"))return;
        object plan=standPendingPlan;var order=J.A(J.V(plan,"order")).Select(Convert.ToString).ToArray();var running=J.A(J.V(plan,"already_running")).Select(Convert.ToString).ToArray();
        standPlanText.Text=(standPendingAction=="start"?"Запуск / продолжение":standPendingForce?"Принудительная остановка QEMU":"Штатное выключение")+"\r\nПорядок: "+String.Join(" → ",order)+"\r\nУже работают: "+String.Join(", ",running)+"\r\nДополнительно запрашивается: "+J.N(plan,"requested_ram_mb")+" МБ RAM, "+J.N(plan,"requested_cores")+" vCPU.\r\nСейчас работают: "+J.N(J.V(plan,"resources"),"running_ram_mb")+" МБ RAM, "+J.N(J.V(plan,"resources"),"running_cores")+" vCPU.\r\n\r\n"+J.S(plan,"warning")+"\r\n\r\nСетевые аргументы участников:\r\n"+String.Join("\r\n",J.D(J.V(plan,"networks")).Select(pair=>pair.Key+": "+ArgText.Format(J.A(pair.Value))));
        var shared=J.A(J.V(plan,"switches"));if(shared.Length>0)standPlanText.Text+="\r\n\r\nОбщие сети · локальный коммутатор:\r\n"+String.Join("\r\n",shared.Select(g=>J.S(g,"name")+": "+String.Join(", ",J.A(J.V(g,"members")).Select(end=>J.S(end,"vm")+" / "+J.S(end,"nic")))))+"\r\nIP/DHCP настраиваются внутри гостей.";
        standPlanNotice.Text=standPendingForce?"ВНИМАНИЕ: остановка QEMU может уничтожить несохранённые данные. Проверь план ниже.":"План действует две минуты. Изменение параметров потребует новой проверки.";
        standPlanNotice.ForeColor=standPendingForce?Theme.Red:Theme.Muted;standConfirmPlan.Text=standPendingForce?"Подтвердить остановку QEMU":"Подтвердить план";standConfirmPlan.Enabled=standDiscardPlan.Enabled=true;
        standIncludeExisting.Checked=J.V(plan,"include_existing") is bool && (bool)J.V(plan,"include_existing");standIncludeExisting.Enabled=false;
    }
    internal static string ForwardNotice(object state){
        var rules=J.A(J.V(state,"rules")).Select(r=>Convert.ToString(r)
            .Replace("tcp:127.0.0.1:","TCP ").Replace("udp:127.0.0.1:","UDP ").Replace("-:"," → ")).ToArray();
        int dropped=J.N(state,"dropped");
        return "Будет доступен выход наружу. Порты 127.0.0.1 → ВМ: "+(rules.Length==0?"нет":String.Join(", ",rules))+
            (dropped>0?"\nНесовместимые правила будут пропущены: "+dropped+".":"");
    }
    internal static Form HotNetworkDialog(object state,out ThemedSelector selector){
        bool prepare=J.V(state,"candidates")!=null;
        var options=J.A(J.V(state,prepare?"candidates":"targets"));
        var form=new Form{Text="Горячая сеть",ClientSize=new Size(680,480),MinimumSize=new Size(540,430),
        StartPosition=FormStartPosition.CenterParent,ShowInTaskbar=false};
        form.AutoScaleMode=AutoScaleMode.Dpi;Theme.Attach(form);
        var body=Theme.Flow(true);body.BackColor=Theme.Bg;
        var pick=Theme.Combo();pick.Dock=DockStyle.None;selector=pick;pick.AccessibleName=prepare?"Адаптер":"Целевая сеть";
        int current=prepare?0:-1;
        foreach(var option in options){
            if(!prepare&&J.S(option,"id")==J.S(state,"choice"))current=pick.Items.Count;
            pick.Items.Add(prepare?J.S(option,"vm")+" / "+J.S(option,"nic")+" · "+J.S(option,"name"):J.S(option,"name"));
        }
        if(current<0)throw new InvalidOperationException("Текущий маршрут отсутствует в списке. Повтори сверку.");
        pick.SelectedIndex=current;
        var end=J.V(state,"endpoint");
        var label=Theme.Label(prepare?"Выбери один адаптер перед запуском стенда":J.S(end,"vm")+" / "+J.S(end,"nic")+" · "+J.S(state,"mac"),11,null,true);
        body.Controls.Add(label);body.Controls.Add(pick);
        var hint=Theme.Label(prepare?"Тестовый режим для временных стендов. Коммутаторы без VLAN и изолированный NAT. После остановки вернётся исходная схема.":
            (J.B(state,"connected")?"Канал подключён":"Канал отключён")+" · "+J.S(options[current],"name")+". При смене подсети TCP/SSH могут прерваться. Проверь адрес и при необходимости обнови DHCP.",10,Theme.Muted);
        body.Controls.Add(hint);
        var notice=Theme.Label("",10,Theme.Text);
        notice.Name="ForwardNotice";
        body.Controls.Add(notice);
        Action preview=()=>{
            int index=pick.SelectedIndex;
            bool external=!prepare&&index>=0&&index<options.Length&&J.S(options[index],"id")=="external";
            notice.Text=external?ForwardNotice(state):"";
            notice.Visible=external;
        };
        pick.SelectedIndexChanged+=(s,e)=>preview();
        preview();
        pick.Margin=new Padding(0,0,0,12);
        Action fit=()=>{int w=Math.Max(1,body.ClientSize.Width-body.Padding.Horizontal);pick.Width=w;notice.MaximumSize=hint.MaximumSize=label.MaximumSize=new Size(w,0);};
        body.Resize+=(s,e)=>fit();
        var buttons=Theme.Flow();buttons.Controls.Add(Theme.Button("Отмена",()=>form.Close()));
        buttons.Controls.Add(Theme.Button(prepare?"Создать план":"Переключить",()=>{form.DialogResult=DialogResult.OK;},true));
        Theme.AuxiliaryDialog(form,new ScrollSurface(body),buttons,"Горячая сеть","Экспериментальный режим · Windows","СТЕНД");
        form.KeyPreview=true;form.KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Escape)form.Close();};fit();
        return form;
    }
    void OpenHotNetwork(){PickHotNetwork(null);}
    void PickHotNetwork(object endpoint){
        if(Busy||selectedStand==null)return;
        if(standPendingPlan!=null){MessageBox.Show(this,"Сначала подтверди или отмени открытый план.");return;}
        string id=J.S(selectedStand,"id");int revision=J.N(selectedStand,"revision");
        Run("Сверяю подключение…",()=>Backend.Call("stand_hot_network",J.O("id",id,"revision",revision,"endpoint",endpoint)),state=>{
            if(J.S(selectedStand,"id")!=id)return;
            var adapters=J.A(J.V(state,"adapters"));
            if(adapters.Length>0){
                using(var choose=new ChoiceDialog("Карта стенда",adapters.Select(a=>J.S(a,"vm")+" / "+J.S(a,"nic")).ToArray())){
                    if(choose.ShowDialog(this)==DialogResult.OK)PickHotNetwork(adapters[choose.Selected]);
                }
                return;
            }
            bool prepare=J.V(state,"candidates")!=null;
            PresentRoute(prepare?null:state);
            var options=J.A(J.V(state,prepare?"candidates":"targets"));
            if(options.Length==0){MessageBox.Show(this,"Для Access запусти стенд обычным способом с поддерживаемой картой и явным MAC. Отдельная подготовка доступна на обычном коммутаторе.");return;}
            ThemedSelector pick;
            using(var form=HotNetworkDialog(state,out pick)){
                if(form.ShowDialog(this)!=DialogResult.OK||pick.SelectedIndex<0)return;
                var selectedOption=options[pick.SelectedIndex];
                if(prepare){
                    PlanStand(id,"start",previewOnly:true,hot:J.O("vm",J.S(selectedOption,"vm"),"nic",J.S(selectedOption,"nic")));
                    return;
                }
                if(J.B(state,"connected")&&J.S(selectedOption,"id")==J.S(state,"choice"))return;
                var request=J.O("id",id,"revision",revision,"target",J.S(selectedOption,"id"),"epoch",J.L(state,"epoch"),
                                "operation",J.S(state,"operation"),"run",J.S(state,"run"));
                request["endpoint"]=J.V(state,"endpoint");request["cable_epoch"]=J.V(state,"cable_epoch");
                bool external=J.S(selectedOption,"id")=="external";
                if(MessageBox.Show(this,J.S(state,"mac")+" → "+J.S(selectedOption,"name")+"\nВозможна смена подсети и потеря TCP/SSH. "+
                    (external?ForwardNotice(state):"Пробросы NAT будут отключены."),
                    "Смена сети до выключения",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
                request["allow_external"]=external;
                Run("Переключаю сеть…",()=>Backend.Call("stand_hot_network",request),result=>{
                    if(J.S(selectedStand,"id")==id)PresentRoute(result);
                    MessageBox.Show(this,J.B(result,"connected")?"Подключено к «"+J.S(selectedOption,"name")+"». Проверь IP в гостевой ОС и при необходимости обнови DHCP.":"Маршрут записан, но канал отключён. Открой горячую сеть для сверки.","Горячая сеть");
                },error=>{
                    if(J.S(selectedStand,"id")==id){PresentRoute(J.O("unknown",true));RefreshNicCard(id);}
                    MessageBox.Show(this,error.Message+" Открой горячую сеть для сверки перед повтором.","Горячая сеть");
                },false);
            }
        });
    }
    void PlanStand(string id,string action,bool force=false,bool previewOnly=false,bool replacePreview=false,object hot=null,object nic=null){
        if(Backend==null||Busy||selectedStand==null||J.S(selectedStand,"id")!=id)return;
        if(standPendingPlan!=null){
            if(standPendingId==id&&!replacePreview){standTabs.SelectedIndex=standPlanTabIndex;standPlanNotice.Text="Сначала подтверди или отмени текущий план. Затем можно выбрать другое действие.";return;}
            string old=J.S(standPendingPlan,"id");Run("Отменяю план предыдущего стенда…",()=>Backend.Call("stand_discard",J.O("plan_id",old)),value=>{standPendingPlan=null;standPendingId=null;PlanStand(id,action,force,previewOnly,hot:hot,nic:nic);});return;
        }
        bool include=action=="stop"&&standIncludeExisting!=null&&!standIncludeExisting.IsDisposed&&standIncludeExisting.Checked;
        standTabs.SelectedIndex=standPlanTabIndex;standPlanNotice.Text="Проверяю план…";standPlanNotice.ForeColor=Theme.Muted;
        Run("Проверяю план стенда…",()=>Backend.Call("stand_plan",J.O("id",id,"action",action,"force",force,"include_existing",include,"hot",hot,"prepare_nic",nic)),plan=>{
            if(J.S(selectedStand,"id")!=id){string stale=J.S(plan,"id");Task.Run(()=>{try{Backend.Call("stand_discard",J.O("plan_id",stale));}catch{}});return;}
            standPendingPlan=plan;standPendingId=id;standPendingAction=action;standPendingForce=force;RenderStandPlan();
            if(!previewOnly&&!force)ConfirmStandPlan(id);
        },error=>{if(standPlanNotice!=null&&!standPlanNotice.IsDisposed){standPlanNotice.Text="План не создан: "+error.Message;standPlanNotice.ForeColor=Theme.Red;}});
    }
    void DiscardStandPlan(){
        if(standPendingPlan==null||Busy)return;string token=J.S(standPendingPlan,"id");
        Run("Отменяю план…",()=>Backend.Call("stand_discard",J.O("plan_id",token)),value=>{
            if(J.S(standPendingPlan,"id")==token){standPendingPlan=null;standPendingId=null;standConfirmPlan.Enabled=standDiscardPlan.Enabled=false;standIncludeExisting.Enabled=true;standPlanNotice.Text="План отменён. VM и диски не изменены.";standPlanNotice.ForeColor=Theme.Muted;}
        });
    }
    void ConfirmStandPlan(string id){
        if(standPendingPlan==null||standPendingId!=id||J.S(selectedStand,"id")!=id||Busy)return;
        string token=J.S(standPendingPlan,"id");standConfirmPlan.Enabled=false;
        bool starting=standPendingAction=="start";
        if(starting)BeginDashboardLaunch(String.Join(", ",J.A(J.V(standPendingPlan,"order")).Select(Convert.ToString)));
        Run("Начинаю операцию стенда…",()=>Backend.Call("stand_execute",J.O("plan_id",token,"confirm",token)),result=>{
            if(standPendingAction=="start")WatchStand(J.S(result,"id"),standPendingPlan);
            standPendingPlan=null;standPendingId=null;StandJobs++;standActiveOperationId=J.S(result,"id");standActiveOperationStandId=id;
            standPlanNotice.Text="Операция запущена; ход операции находится во вкладке «Журнал».";standPlanNotice.ForeColor=Theme.Muted;standDiscardPlan.Enabled=false;standIncludeExisting.Enabled=true;
            standOperationPanel.SetOperation(standActiveOperationId);standTabs.SelectedIndex=standJournalTabIndex;
        },error=>{if(starting)LaunchFailed();standConfirmPlan.Enabled=false;standPlanNotice.Text="Исход запуска не подтверждён: "+error.Message+". Открой «Состояние операции» и проверь стенд перед новым планом.";standPlanNotice.ForeColor=Theme.Red;});
    }
    void ReadStandOperation(string id){
        if(Backend==null||Busy)return;standTabs.SelectedIndex=standJournalTabIndex;
        Read("Читаю состояние стенда…",()=>Backend.Call("stand_overview",J.O("id",id)),result=>{
            if(J.S(selectedStand,"id")!=id)return;string op=J.S(result,"operation_id");
            if(!String.IsNullOrEmpty(op)){standActiveOperationId=op;standActiveOperationStandId=id;standOperationPanel.SetOperation(op);}
            else {standActiveOperationId=null;standActiveOperationStandId=null;standOperationPanel.ShowEmpty("Состояние стенда: "+StandOperationWindow.StateName(J.S(result,"state"))+". Групповых операций в этом сеансе нет.");}
        },null,"stand-overview/"+id);
    }
    void RemoveStand(object row){
        if(row==null||Busy)return;string id=J.S(row,"id");int revision=J.N(row,"revision");
        if(MessageBox.Show(this,"Удалить только папку «"+J.S(row,"name")+"» из библиотеки?\n\nVM, диски, снимки и работающие процессы останутся. Журнал будет сохранён для диагностики. Выполняющаяся операция блокирует удаление.","Удаление стенда",MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes)return;
        Run("Удаляю определение стенда…",()=>Backend.Call("stand_remove",J.O("id",id,"revision",revision,"confirm",id)),result=>{try{StandDiagramLayout.Delete(RootPath,id);}catch(Exception error){footer.Text="Стенд удалён, расположение схемы осталось: "+error.Message;}selectedStand=null;restoreStand=null;standDetail.Visible=false;SelectVm(selected);LoadStands();});
    }
    void DuplicateStand(object row){
        if(row==null||Busy)return;using(var form=new MotionDialog()){
            Theme.Form(form,690,500);form.Text="Копия стенда";var fields=Theme.Fields();string label=J.S(row,"name");var name=Theme.Input(label.Substring(0,Math.Min(110,label.Length))+" · копия");Theme.Row(fields,"Название копии",name,true);Theme.Row(fields,"",Theme.Label("Копируются ссылки на те же VM, связи и порядок. Диски не клонируются.\nОдновременная работа стендов с одной VM может быть несовместима.",10,Theme.Muted),true);
            var buttons=Theme.Flow();buttons.Controls.Add(Theme.Button("Создать копию",()=>{string title=name.Text;form.RunWrite(this,"Дублирую определение…",()=>Backend.Call("stand_duplicate",J.O("id",J.S(row,"id"),"revision",J.N(row,"revision"),"name",title)),result=>{form.Close();selectedStand=result;ShowStand();LoadStands();});},true));buttons.Controls.Add(Theme.Button("Отмена",form.Close));Theme.AuxiliaryDialog(form,fields,buttons,"Копия стенда","VM и образы остаются общими.");form.ShowDialog(this);
        }
    }
    static string PrettyJson(string raw){
        if(String.IsNullOrEmpty(raw))return "";
        var sb=new System.Text.StringBuilder(raw.Length+128);
        int indent=0;bool inString=false,escape=false;
        foreach(char ch in raw){
            if(inString){
                sb.Append(ch);
                if(escape)escape=false;
                else if(ch=='\\')escape=true;
                else if(ch=='"')inString=false;
                continue;
            }
            if(Char.IsWhiteSpace(ch))continue;
            if(ch=='"'){inString=true;sb.Append(ch);}
            else if(ch=='{'||ch=='['){sb.Append(ch);indent++;sb.Append("\r\n");sb.Append(' ',indent*2);}
            else if(ch=='}'||ch==']'){indent=Math.Max(0,indent-1);sb.Append("\r\n");sb.Append(' ',indent*2);sb.Append(ch);}
            else if(ch==','){sb.Append(",\r\n");sb.Append(' ',indent*2);}
            else if(ch==':'){sb.Append(": ");}
            else sb.Append(ch);
        }
        return sb.ToString();
    }
    void ExportStand(string id){
        if(Busy)return;Read("Готовлю отчёт стенда…",()=>Backend.Call("stand_report_preview",J.O("id",id)),ShowStandReport);
    }
    void ShowStandReport(object preview){
            using(var form=new MotionDialog()){
                Theme.Form(form,860,720);form.Text="Предпросмотр отчёта стенда";
                string rawText=J.S(preview,"text"),prettyText=PrettyJson(rawText),sha=J.S(preview,"sha256");
                object parsed=null;try{parsed=J.Json().DeserializeObject(rawText);}catch{}
                var def=J.V(parsed,"definition");
                int memberCount=J.A(J.V(def,"members")).Length,opCount=J.A(J.V(parsed,"operations")).Length;
                var body=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,BackColor=Theme.Bg,Margin=Padding.Empty,Padding=Padding.Empty};
                body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
                body.RowStyles.Add(new RowStyle(SizeType.AutoSize));body.RowStyles.Add(new RowStyle(SizeType.Percent,100));
                var summary=new ReferenceDataCard{Dock=DockStyle.Top,Margin=new Padding(0,0,0,12)};
                summary.Present(
                    new[]{"Участников","Операций","Размер JSON","Контрольная сумма"},
                    new[]{memberCount.ToString(),opCount.ToString(),(rawText.Length/1024.0).ToString("0.0")+" КБ",sha.Length>12?sha.Substring(0,12)+"…":sha});
                var text=Theme.Editor(prettyText);text.ReadOnly=true;text.Font=new Font("Consolas",9.5F);text.Margin=Padding.Empty;
                body.Controls.Add(summary,0,0);body.Controls.Add(text,0,1);
                var buttons=Theme.Flow();
                Button copyButton=null;
                copyButton=Theme.Button("Скопировать JSON",()=>{try{Clipboard.SetText(prettyText);copyButton.Text="Скопировано";}catch{}});
                var saveButton=Theme.Button("Сохранить JSON…",()=>{string path=Theme.File(true,"Отчёт JSON|*.json");if(path==null)return;form.RunWrite(this,"Сохраняю проверенный отчёт…",()=>Backend.Call("stand_report_save",J.O("id",J.S(preview,"id"),"path",path,"sha256",sha)),result=>form.Close());},true);
                var closeButton=Theme.Button("Отмена",form.Close);
                buttons.Controls.Add(copyButton);buttons.Controls.Add(saveButton);buttons.Controls.Add(closeButton);
                Theme.AuxiliaryDialog(form,body,buttons,"Проверь отчёт перед передачей","Без дисков и RAM. Имена заменены; автоматической отправки нет.","ОТЧЁТ СТЕНДА");
                form.Shown+=(s,e)=>saveButton.Focus();
                form.ShowDialog(this);
            }
    }
}

class StandTreeButton : PolarButton {
    Font rowFont,statusFont;
    protected float rowScale=1F;
    string status="checking";
    public string Status{get{return status;}set{if(status!=value){status=value;Invalidate();}}}
    protected override void OnPaint(PaintEventArgs e){
        Color fill=NavigationSelected?Theme.Selected:Theme.Panel;
        if(Enabled&&!Theme.HighContrast){
            if(IsPressed)fill=Theme.Pressed;
            else if(Hovered&&!NavigationSelected)fill=Theme.Hover;
        }
        e.Graphics.Clear(fill);
        foreach(Control child in Controls)if(child.BackColor!=fill)child.BackColor=fill;
        if(NavigationSelected&&this is StandFolderButton)
            using(var stripe=new SolidBrush(Theme.HighContrast?Theme.OnSelected:Theme.StateColor(Status)))
                e.Graphics.FillRectangle(stripe,0,0,(int)Math.Round(4*rowScale),Height);
        var bounds=Rectangle.FromLTRB(Padding.Left,Padding.Top,Width-Padding.Right,Height-Padding.Bottom);
        var flags=TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding;
        int split=Text.IndexOf('\n');
        Color ink=NavigationSelected?Theme.OnSelected:Theme.Text;
        if(this is StandFolderButton&&split>0){
            string title=Text.Substring(0,split),summary=Text.Substring(split+1);
            int titleHeight=TextRenderer.MeasureText(title,Font,bounds.Size,flags).Height;
            int summaryHeight=TextRenderer.MeasureText(summary,statusFont,bounds.Size,flags).Height;
            int y=Math.Max(bounds.Top,(Height-titleHeight-summaryHeight)/2);
            TextRenderer.DrawText(e.Graphics,title,Font,new Rectangle(bounds.X,y,bounds.Width,titleHeight),ink,flags);
            TextRenderer.DrawText(e.Graphics,summary,statusFont,new Rectangle(bounds.X,y+titleHeight,bounds.Width,summaryHeight),Theme.HighContrast?ink:Theme.Muted,flags);
        }else TextRenderer.DrawText(e.Graphics,Text,Font,bounds,ink,flags|TextFormatFlags.VerticalCenter);
        if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(e.Graphics,bounds,Theme.Text,fill);
    }
    public StandTreeButton(){statusFont=UiTypography.Make(10,400);Font=rowFont=UiTypography.Make(11,500);CornerRadius=0;Quiet=true;}
    protected override void OnParentChanged(EventArgs e){
        base.OnParentChanged(e);
        var panel=Parent as VirtualLibraryPanel;
        if(panel==null||Math.Abs(panel.RowScale-rowScale)<.001F)return;
        // A row materialised after the form was scaled has not inherited that pass.
        float factor=panel.RowScale/rowScale;Scale(new SizeF(factor,factor));
        if(!panel.VirtualMode)MaximumSize=new Size(Math.Max(1,panel.ClientSize.Width-Margin.Horizontal),0);
    }
    protected override void ScaleControl(SizeF factor,BoundsSpecified specified){
        base.ScaleControl(factor,specified);
        if((specified&BoundsSpecified.Width)==0||factor.Width<=0)return;
        var panel=Parent as VirtualLibraryPanel;
        float next=panel==null?rowScale*factor.Width:panel.RowScale;
        if(Math.Abs(next-rowScale)<.001F)return;
        rowScale=next;bool child=this is StandMemberButton;
        int pad=(int)Math.Round(8*next);
        Padding=new Padding((int)Math.Round((36)*next),pad,(int)Math.Round((child?36:34)*next),pad);
        UiTypography.SetGdi(this,ref rowFont,11*next,500);
        statusFont.Dispose();statusFont=UiTypography.Gdi(10*next,400);
        LayoutMenuTrigger();
    }
    protected virtual void LayoutMenuTrigger(){}
    protected override void Dispose(bool disposing){
        base.Dispose(disposing);
        if(disposing&&rowFont!=null){rowFont.Dispose();rowFont=null;statusFont.Dispose();}
    }
    string measuredText;Font measuredFont;int measuredWidth;Padding measuredPadding;Size measuredMinimum,measuredSize;
    public override Size GetPreferredSize(Size proposedSize){
        int width=MaximumSize.Width>0?MaximumSize.Width:proposedSize.Width>0?proposedSize.Width:Width;
        width=Math.Max(MinimumSize.Width,width);
        if(measuredText==Text&&Object.ReferenceEquals(measuredFont,Font)&&measuredWidth==width&&measuredPadding==Padding&&measuredMinimum==MinimumSize)return measuredSize;
        int height=TextRenderer.MeasureText(Text,Font,new Size(Math.Max(1,width-Padding.Horizontal-1),Int32.MaxValue),TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix).Height+Padding.Vertical+2;
        measuredText=Text;measuredFont=Font;measuredWidth=width;measuredPadding=Padding;measuredMinimum=MinimumSize;measuredSize=new Size(width,Math.Max(MinimumSize.Height,height));return measuredSize;
    }
}

sealed class StandChevron : PolarButton {
    protected override void OnPaint(PaintEventArgs e){
        e.Graphics.Clear(BackColor);
        float side=Math.Min(Width,Height)*.54F;
        e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        ReferenceIcons.Draw(e.Graphics,IconName,new RectangleF((Width-side)/2,(Height-side)/2,side,side),Hovered?Theme.Accent:Theme.Muted);
        if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(e.Graphics,ClientRectangle);
    }
}

sealed class StandFolderButton : StandTreeButton {
    readonly StandChevron toggle;
    readonly CardMenuTrigger menuTrigger;
    public bool Expanded{set{toggle.IconName=value?"chevron-down":"chevron-right";toggle.Invalidate();toggle.AccessibleName=value?"Свернуть участников стенда":"Раскрыть участников стенда";}}
    public StandFolderButton(string text,Action select,Action expand,Action<Control> openMenu=null){
        Text=text;CornerRadius=0;AutoSize=true;MinimumSize=new Size(118,57);Padding=new Padding(36,8,34,8);Margin=new Padding(0,0,0,8);
        BackColor=Theme.Panel;ForeColor=Theme.Text;TextAlign=ContentAlignment.MiddleLeft;Click+=(s,e)=>select();
        toggle=new StandChevron{Size=new Size(32,32),BackColor=Theme.Panel};toggle.Click+=(s,e)=>expand();Expanded=false;Controls.Add(toggle);
        menuTrigger=new CardMenuTrigger("Действия стенда",openMenu){BackColor=Theme.Panel};Controls.Add(menuTrigger);
        LayoutMenuTrigger();
    }
    protected override void LayoutMenuTrigger(){
        if(menuTrigger==null)return;
        int side=(int)Math.Round(30*rowScale);
        toggle.SetBounds((int)Math.Round(5*rowScale),(Height-side)/2,side,side);
        float scale=Padding.Left/36F;if(scale<=0)scale=1F;
        int size=(int)Math.Round(24*scale),edge=(int)Math.Round(6*scale);
        menuTrigger.SetBounds(Math.Max(0,Width-size-edge),Math.Max(0,(Height-size)/2),size,size);
    }
    protected override void OnSizeChanged(EventArgs e){base.OnSizeChanged(e);LayoutMenuTrigger();}
    protected override void OnBackColorChanged(EventArgs e){base.OnBackColorChanged(e);Color fill=NavigationSelected?Theme.Selected:BackColor;if(toggle!=null)toggle.BackColor=fill;if(menuTrigger!=null)menuTrigger.BackColor=fill;}
}

sealed class StandMemberButton : StandTreeButton {
    public readonly string StandId,VmName;readonly bool last;bool selected;
    readonly CardMenuTrigger menuTrigger;
    public bool Selected {get{return selected;}set{if(selected==value)return;selected=NavigationSelected=value;BackColor=value?Theme.Card:Theme.Panel;ForeColor=value?Theme.OnSelected:Theme.Text;Invalidate();}}
    public StandMemberButton(string stand,string vm,bool last,Action<Control> openMenu=null){
        StandId=stand;VmName=vm;this.last=last;CornerRadius=0;Quiet=true;AutoSize=true;MinimumSize=new Size(112,40);Padding=new Padding(36,8,36,8);
        Margin=new Padding(12,0,0,last?6:0);TextAlign=ContentAlignment.MiddleLeft;BackColor=Theme.Panel;ForeColor=Theme.Text;AccessibleDescription="stand-member";
        menuTrigger=new CardMenuTrigger("Действия машины",openMenu){BackColor=Theme.Panel};Controls.Add(menuTrigger);
        LayoutMenuTrigger();
    }
    protected override void LayoutMenuTrigger(){
        if(menuTrigger==null)return;
        float scale=Padding.Left/36F;if(scale<=0)scale=1F;
        int size=(int)Math.Round(24*scale),edge=(int)Math.Round(6*scale);
        menuTrigger.SetBounds(Math.Max(0,Width-size-edge),Math.Max(0,(Height-size)/2),size,size);
    }
    protected override void OnSizeChanged(EventArgs e){base.OnSizeChanged(e);LayoutMenuTrigger();}
    protected override void OnBackColorChanged(EventArgs e){base.OnBackColorChanged(e);if(menuTrigger!=null)menuTrigger.BackColor=NavigationSelected?Theme.Selected:BackColor;}
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);int middle=Height/2;float scale=Padding.Left/36F;
        using(var pen=new Pen(Theme.Muted,Math.Max(1,scale))){
            e.Graphics.DrawLine(pen,10*scale,0,10*scale,last?middle:Height);
            e.Graphics.DrawLine(pen,10*scale,middle,24*scale,middle);
        }
        e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using(var brush=new SolidBrush(Theme.StateColor(Status)))e.Graphics.FillEllipse(brush,20*scale,middle-4*scale,8*scale,8*scale);
    }
}

sealed class StandOperationPanel : Panel {
    internal Func<bool,Task<object>> StatusProvider {get;set;}
    readonly Backend backend;readonly Action loadLatest;readonly ThemedEditor log=Theme.Editor();readonly Label status=Theme.Label("Операций стенда пока нет.",10,Theme.Muted);
    readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer{Interval=1800};readonly Button cancel;string operation;bool pending;
    public StandOperationPanel(Backend backend,Action loadLatest=null){
        this.backend=backend;this.loadLatest=loadLatest;BackColor=Theme.Bg;Padding=new Padding(0,8,0,0);
        status.Dock=DockStyle.Top;status.AutoSize=false;status.Height=40;status.Padding=new Padding(0,0,0,8);status.TextAlign=ContentAlignment.MiddleLeft;
        log.Visible=false;log.Dock=DockStyle.Top;log.Height=120;log.ReadOnly=true;log.AccessibleName="Журнал операции стенда";log.Text="Операций стенда пока нет.";
        var buttons=Theme.Flow();buttons.Dock=DockStyle.Top;buttons.AutoSize=false;buttons.Height=64;buttons.Padding=new Padding(0,12,0,0);
        cancel=Theme.Button("Отменить будущие этапы",()=>{if(MessageBox.Show(FindForm(),"Остановить будущие этапы? Запущенные VM останутся работать.","Отмена",MessageBoxButtons.YesNo)==DialogResult.Yes)Request(true);});cancel.Enabled=false;cancel.Visible=false;
        buttons.Controls.Add(cancel);buttons.Controls.Add(Theme.Button("Обновить журнал",()=>{if(String.IsNullOrEmpty(operation)){if(this.loadLatest!=null)this.loadLatest();}else Request(false);}));
        Controls.Add(buttons);Controls.Add(log);Controls.Add(status);
        timer.Tick+=(s,e)=>Request(false);VisibleChanged+=(s,e)=>{if(Visible&&!String.IsNullOrEmpty(operation)){timer.Start();Request(false);}else timer.Stop();};
    }
    public void SetOperation(string id){
        if(String.IsNullOrEmpty(id))return;if(operation!=id){operation=id;log.Visible=true;status.Text="Читаю состояние операции…";log.Text="";cancel.Enabled=false;}
        if(Visible)timer.Start();Request(false);
    }
    public void ShowEmpty(string message){operation=null;timer.Stop();status.Text=message;status.ForeColor=Theme.Muted;status.Text="Операций стенда пока нет.";log.Text="";log.Visible=false;cancel.Visible=false;cancel.Enabled=false;}
    async void Request(bool stop){
        if(pending||IsDisposed||String.IsNullOrEmpty(operation))return;pending=true;string current=operation;
        try{
            Program.EnsureUiContext();
            object result=await (StatusProvider!=null?StatusProvider(stop):Task.Run(()=>backend.Call(stop?"stand_cancel":"stand_status",J.O("operation_id",current))));
            if(IsDisposed||operation!=current)return;string state=J.S(result,"state");
            status.Text=StandOperationWindow.StateName(state)+" · "+J.S(result,"phase")+" · "+J.S(result,"current");status.ForeColor=state=="failed"||state=="error"||state=="interrupted"?Theme.Red:state=="completed"?Theme.Green:Theme.Text;
            var events=J.A(J.V(result,"events"));string errorText=J.S(result,"error");log.Text=events.Length==0&&String.IsNullOrEmpty(errorText)?"Событий пока нет.":String.Join("\r\n",events.Select(item=>J.S(item,"vm")+" · "+J.S(item,"phase")))+(String.IsNullOrEmpty(errorText)?"":"\r\n"+errorText);log.Height=Math.Min(250,Math.Max(72,events.Length*22+48));
            cancel.Enabled=state=="running"||state=="queued";cancel.Visible=cancel.Enabled;log.Visible=events.Length>0||!String.IsNullOrEmpty(errorText);if(!cancel.Enabled)timer.Stop();
        }catch(Exception error){if(!IsDisposed&&operation==current){status.Text="Не удалось прочитать состояние: "+error.Message;status.ForeColor=Theme.Red;}}
        finally{pending=false;}
    }
    protected override void Dispose(bool disposing){if(disposing)timer.Dispose();base.Dispose(disposing);}
}

sealed class StandOperationWindow : MotionDialog {
    internal Func<bool,Task<object>> StatusProvider {get;set;}
    readonly Backend backend;readonly string operation;readonly ThemedEditor log=Theme.Editor();readonly Label status=Theme.Label("Читаю состояние…",12);
    readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer{Interval=1000};bool pending;
    readonly Button cancel;
    public static string StateName(string value){switch(value){case "empty":return "Нет участников";case "queued":return "В очереди";case "running":return "Работает";case "partial":return "Работает частично";case "starting":return "Запускается";case "stopping":return "Выключается";case "stopped":return "Выключен";case "completed":return "Операция завершена";case "cancelled":return "Отменено";case "interrupted":return "Прервано; нужна сверка";case "error":case "failed":return "Ошибка";default:return "Состояние неизвестно";}}
    public StandOperationWindow(Backend backend,string operation){
        this.backend=backend;this.operation=operation;Theme.Form(this,850,700);Text="Операция стенда";log.ReadOnly=true;
        var body=new Panel{Dock=DockStyle.Fill,Padding=Theme.ContentInset};status.Dock=DockStyle.Top;log.Dock=DockStyle.Fill;body.Controls.Add(log);body.Controls.Add(status);
        cancel=Theme.Button("Отменить будущие этапы",()=>{if(MessageBox.Show(this,"Остановить будущие этапы? Запущенные VM останутся работать.","Отмена",MessageBoxButtons.YesNo)==DialogResult.Yes)Request(true);});
        var buttons=Theme.Flow();buttons.Controls.Add(cancel);buttons.Controls.Add(Theme.Button("Закрыть",Close));Theme.AuxiliaryDialog(this,body,buttons,"Ход операции","Этапы QEMU; процент загрузки гостевой ОС не измеряется.");
        timer.Tick+=(s,e)=>Request(false);Shown+=(s,e)=>{timer.Start();Request(false);};FormClosed+=(s,e)=>{timer.Stop();timer.Dispose();};
    }
    async void Request(bool stop){
        if(pending||IsDisposed)return;pending=true;
        try{
            Program.EnsureUiContext();
            object result=await (StatusProvider!=null?StatusProvider(stop):Task.Run(()=>backend.Call(stop?"stand_cancel":"stand_status",J.O("operation_id",operation))));if(IsDisposed)return;
            string state=J.S(result,"state");status.Text=StateName(state)+" · "+J.S(result,"phase")+" · "+J.S(result,"current");
            log.Text=String.Join("\r\n",J.A(J.V(result,"events")).Select(item=>J.S(item,"vm")+" · "+J.S(item,"phase")))+"\r\n\r\n"+J.S(result,"error");cancel.Enabled=state=="running"||state=="queued";
            if(!cancel.Enabled)timer.Stop();
        }catch(Exception error){if(!IsDisposed)status.Text="Не удалось прочитать состояние: "+error.Message;}finally{pending=false;}
    }
}

sealed class StandTopologyCanvas : Control {
    public bool ReferenceNetworkMode {get;set;}public int ReferenceViewportHeight {get;set;}
    readonly Func<string,object> vmRow;
    string[] machines;object[] switches,multicast,links;int diagramHeight,focusedNetwork=-1;
    readonly Dictionary<string,Point> positions=new Dictionary<string,Point>(StringComparer.Ordinal);
    object overview;int zoomPercent=100;string dragKey,focusedKey;Point dragStart,dragOriginal;bool moved,suppressClick;
    readonly ToolTip nodeTip=Theme.ToolTip();
    string hoverKey;
    // Keep saved coordinates in logical units. Hit testing, painting and
    // dragging all use the same transform, including the editor zoom.
    float dpiScale=1F;
    float DiagramScale {get{return dpiScale*zoomPercent/100F;}}
    int Px(int units){return (int)Math.Round(units*dpiScale);}
    protected override void ScaleControl(SizeF factor,BoundsSpecified specified){
        if((specified&BoundsSpecified.Width)!=0&&factor.Width>0)dpiScale*=factor.Width;
        base.ScaleControl(factor,specified);if(machines!=null)Measure();
    }
    public event Action<string,int> ConnectionSelected;
    public event Action<string> VmSelected;
    public event Action<Dictionary<string,Point>> PlacementChanged;
    public bool AllowMove {get;set;}
    public int ZoomPercent {get{return zoomPercent;}set{int next=Math.Max(75,Math.Min(150,value));if(next==zoomPercent)return;zoomPercent=next;Measure();Invalidate();}}
    HashSet<string> ActiveKeys(){var keys=new HashSet<string>(machines==null?new string[0]:machines.Select(name=>"vm:"+name),StringComparer.Ordinal);if(switches!=null)for(int i=0;i<switches.Length+multicast.Length+links.Length;i++)keys.Add(NetworkKey(i));return keys;}
    public Dictionary<string,Point> Positions(){var active=ActiveKeys();return positions.Where(item=>active.Contains(item.Key)).ToDictionary(item=>item.Key,item=>item.Value,StringComparer.Ordinal);}
    public void SetPositions(Dictionary<string,Point> values){positions.Clear();if(values!=null)foreach(var item in values)positions[item.Key]=item.Value;Measure();Invalidate();}
    public void ApplyStatus(object value){overview=value;
        if(hoverKey!=null)for(int i=0;i<switches.Length;i++)if(hoverKey==NetworkKey(i))nodeTip.SetToolTip(this,NetworkDetails(i));
        var summaries=new List<string>{"Срез состояния QEMU и коммутаторов; связь внутри гостевых ОС не проверена."};
        foreach(string name in machines)if(vmRow!=null&&vmRow(name)==null)summaries.Add(name+": VM отсутствует.");
        foreach(var item in J.D(J.V(value,"members")))summaries.Add(item.Key+": "+Theme.State(Convert.ToString(item.Value)));
        foreach(var group in switches){object diag=SwitchDiagnostic(group);summaries.Add(J.S(group,"name")+": "+SwitchCaption(diag));}
        for(int i=0;i<switches.Length;i++)summaries.Add(NetworkDetails(i));
        AccessibleDescription=String.Join(" ",summaries);Invalidate();}
    public StandTopologyCanvas(object stand,Func<string,object> vmRow=null,Dictionary<string,Point> initialPositions=null){
        this.vmRow=vmRow;
        BackColor=Theme.Bg;ForeColor=Theme.Text;AccessibleName="Схема сетей стенда";AccessibleDescription="Виртуальные машины слева, сети и соединения справа. Tab переводит фокус на схему; стрелки выбирают связь, Enter открывает её настройки.";TabStop=true;
        SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
        if(initialPositions!=null)foreach(var item in initialPositions)positions[item.Key]=item.Value;Load(stand);
    }
    public void Load(object stand){
        machines=J.A(J.V(stand,"members")).Select(Convert.ToString).ToArray();
        switches=J.A(J.V(stand,"switches"));multicast=J.A(J.V(stand,"multicast"));links=J.A(J.V(stand,"links"));
        Measure();
        focusedNetwork=Math.Min(focusedNetwork,switches.Length+multicast.Length+links.Length-1);
        if(focusedKey!=null&&!ActiveKeys().Contains(focusedKey))focusedKey=null;
        if(hoverKey!=null){hoverKey=null;nodeTip.SetToolTip(this,null);}
        Invalidate();
    }
    void Measure(){var active=ActiveKeys();int content=Math.Max(Math.Max(machines.Length,switches.Length+multicast.Length+links.Length)*90+120,positions.Where(item=>active.Contains(item.Key)).Select(item=>item.Value.Y+110).DefaultIfEmpty(0).Max());diagramHeight=Math.Max(Px(330),(int)Math.Ceiling(content*DiagramScale));Height=diagramHeight;}
    public override Size GetPreferredSize(Size proposedSize){return new Size(Math.Max(1,proposedSize.Width),ReferenceNetworkMode?Math.Max(diagramHeight,ReferenceViewportHeight):diagramHeight);}
    int NodeWidth(){return Math.Max(Px(90),Math.Min((int)(220*DiagramScale),(ClientSize.Width-Px(158))/2));}
    int NodeHeight(){return (int)(80*DiagramScale);}
    Rectangle Node(string key,int column,int index){int width=NodeWidth(),available=Math.Max(1,ClientSize.Width-2*Px(16)-width);Point value;bool custom=positions.TryGetValue(key,out value);if(!custom)value=new Point(column==0?0:1000,55+index*90);
        int x=Px(16)+(int)((long)available*value.X/1000),y=(int)(value.Y*DiagramScale);return new Rectangle(x,y,width,NodeHeight());}
    string NetworkKey(int index){
        object row;string kind;if(index<switches.Length){row=switches[index];kind="switch";}
        else if(index<switches.Length+multicast.Length){row=multicast[index-switches.Length];kind="mcast";}
        else{row=links[index-switches.Length-multicast.Length];kind="tcp";}
        string id=J.S(row,"id");return kind+":"+(id.Length==32?id:index.ToString());
    }
    int NetworkAt(Point point){
        for(int i=switches.Length+multicast.Length+links.Length-1;i>=0;i--)if(Node(NetworkKey(i),1,i).Contains(point))return i;return -1;
    }
    string VmAt(Point point){
        for(int i=machines.Length-1;i>=0;i--)if(Node("vm:"+machines[i],0,i).Contains(point))return machines[i];return null;
    }
    object[] DiagramMembers(object group,object diagnostic){
        var saved=J.A(J.V(group,"members"));
        if(J.B(diagnostic,"projected"))return J.A(J.V(diagnostic,"members"));
        return diagnostic==null?saved:saved.Concat(J.A(J.V(diagnostic,"members")).Where(m=>J.B(m,"temporary"))).ToArray();
    }
    internal string NetworkDetails(int index){
        if(index<0)return "";
        if(index<switches.Length){
            var group=switches[index];
            return "Коммутатор «"+J.S(group,"name")+"» · "+SwitchCaption(SwitchDiagnostic(group))+"\n"+
                String.Join("\n",DiagramMembers(group,SwitchDiagnostic(group)).Select(end=>
                    (J.S(end,"vm")+" / "+J.S(end,"nic")+" "+(J.B(end,"temporary")?"до выключения · "+J.S(end,"mac"):StandNetworkEditorWindow.VlanPortText(group,end))).TrimEnd()));
        }
        index-=switches.Length;
        if(index<multicast.Length)return "MCAST "+J.S(multicast[index],"address")+":"+J.N(multicast[index],"port")+": "+String.Join(", ",J.A(J.V(multicast[index],"members")).Select(end=>J.S(end,"vm")+" / "+J.S(end,"nic")));
        var link=links[index-multicast.Length];return "TCP: "+J.S(J.V(link,"listen"),"vm")+" / "+J.S(J.V(link,"listen"),"nic")+" → "+J.S(J.V(link,"connect"),"vm")+" / "+J.S(J.V(link,"connect"),"nic");
    }
    Point DefaultPosition(string key){if(key.StartsWith("vm:")){int i=Array.IndexOf(machines,key.Substring(3));return new Point(0,55+Math.Max(0,i)*90);}for(int i=0;i<switches.Length+multicast.Length+links.Length;i++)if(NetworkKey(i)==key)return new Point(1000,55+i*90);return new Point(0,55);}
    void Place(string key,Point value){positions[key]=new Point(Math.Max(0,Math.Min(1000,value.X)),Math.Max(55,Math.Min(8000,value.Y)));Measure();Invalidate();}
    protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(!AllowMove||e.Button!=MouseButtons.Left)return;int index=NetworkAt(e.Location);string vm=VmAt(e.Location);dragKey=vm!=null?"vm:"+vm:index>=0?NetworkKey(index):null;if(dragKey==null)return;
        focusedKey=dragKey;dragStart=e.Location;if(!positions.TryGetValue(dragKey,out dragOriginal))dragOriginal=DefaultPosition(dragKey);moved=false;Capture=true;Focus();}
    protected override void OnMouseMove(MouseEventArgs e){base.OnMouseMove(e);if(dragKey!=null&&AllowMove&&Capture){int dx=e.X-dragStart.X,dy=e.Y-dragStart.Y;if(Math.Abs(dx)+Math.Abs(dy)>3)moved=true;if(moved){int available=Math.Max(1,ClientSize.Width-2*Px(16)-NodeWidth());Place(dragKey,new Point(dragOriginal.X+(int)((long)dx*1000/available),dragOriginal.Y+(int)(dy/DiagramScale)));}Cursor=Cursors.SizeAll;return;}
        int index=NetworkAt(e.Location);string vm=VmAt(e.Location);Cursor=(ConnectionSelected!=null&&index>=0)||(VmSelected!=null&&vm!=null)?Cursors.Hand:AllowMove&&(index>=0||vm!=null)?Cursors.SizeAll:Cursors.Default;
        string key=vm!=null?"vm:"+vm:index<0?null:NetworkKey(index);if(key==hoverKey)return;
        hoverKey=key;Invalidate();
        string tip=index>=0?NetworkDetails(index):vm==null?"":vm+" · "+(vmRow!=null&&vmRow(vm)==null?"VM отсутствует":"открыть список адаптеров");if(nodeTip.GetToolTip(this)!=tip)nodeTip.SetToolTip(this,tip);}
    protected override void OnMouseUp(MouseEventArgs e){bool changed=dragKey!=null&&moved;dragKey=null;moved=false;Capture=false;if(changed){suppressClick=true;if(PlacementChanged!=null)PlacementChanged(Positions());}base.OnMouseUp(e);}
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hoverKey=null;nodeTip.SetToolTip(this,null);Invalidate();}
    protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
    protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
    void SelectNetwork(int index){if(index<0||ConnectionSelected==null)return;focusedNetwork=index;focusedKey=NetworkKey(index);Invalidate();
        if(index<switches.Length)ConnectionSelected("switch",index);
        else if(index<switches.Length+multicast.Length)ConnectionSelected("mcast",index-switches.Length);
        else ConnectionSelected("tcp",index-switches.Length-multicast.Length);
    }
    protected override bool IsInputKey(Keys keyData){return new[]{Keys.Up,Keys.Down,Keys.Left,Keys.Right}.Contains(keyData&Keys.KeyCode)||base.IsInputKey(keyData);}
    protected override void OnKeyDown(KeyEventArgs e){base.OnKeyDown(e);int count=switches.Length+multicast.Length+links.Length;
        if(AllowMove&&e.Control&&focusedKey!=null&&new[]{Keys.Left,Keys.Right,Keys.Up,Keys.Down}.Contains(e.KeyCode)){
            Point value;if(!positions.TryGetValue(focusedKey,out value))value=DefaultPosition(focusedKey);
            Place(focusedKey,new Point(value.X+(e.KeyCode==Keys.Left?-20:e.KeyCode==Keys.Right?20:0),value.Y+(e.KeyCode==Keys.Up?-16:e.KeyCode==Keys.Down?16:0)));
            if(PlacementChanged!=null)PlacementChanged(Positions());e.Handled=true;return;
        }
        if(e.KeyCode==Keys.Left&&machines.Length>0){focusedKey="vm:"+machines[0];focusedNetwork=-1;AccessibleDescription="VM "+machines[0]+". Enter открывает адаптеры.";e.Handled=true;Invalidate();return;}
        if(focusedKey!=null&&focusedKey.StartsWith("vm:",StringComparison.Ordinal)){
            int vmIndex=Array.IndexOf(machines,focusedKey.Substring(3));
            if(e.KeyCode==Keys.Up||e.KeyCode==Keys.Down){vmIndex=Math.Max(0,Math.Min(machines.Length-1,vmIndex+(e.KeyCode==Keys.Up?-1:1)));focusedKey="vm:"+machines[vmIndex];AccessibleDescription="VM "+machines[vmIndex]+". Enter открывает адаптеры.";e.Handled=true;Invalidate();return;}
            if(e.KeyCode==Keys.Enter||e.KeyCode==Keys.Space){if(vmIndex>=0&&VmSelected!=null)VmSelected(machines[vmIndex]);e.Handled=true;return;}
            if(e.KeyCode==Keys.Right){focusedKey=null;focusedNetwork=-1;}
        }
        if(count==0)return;
        if(e.KeyCode==Keys.Down||e.KeyCode==Keys.Right){focusedNetwork=Math.Min(count-1,focusedNetwork+1);focusedKey=NetworkKey(focusedNetwork);e.Handled=true;Invalidate();}
        else if(e.KeyCode==Keys.Up||e.KeyCode==Keys.Left){focusedNetwork=Math.Max(0,focusedNetwork-1);focusedKey=NetworkKey(focusedNetwork);e.Handled=true;Invalidate();}
        else if(e.KeyCode==Keys.Enter||e.KeyCode==Keys.Space){SelectNetwork(focusedNetwork<0?0:focusedNetwork);e.Handled=true;}
        if(Focused&&focusedNetwork>=0)AccessibleDescription=NetworkDetails(focusedNetwork)+". Enter открывает настройки.";
    }
    protected override void OnMouseClick(MouseEventArgs e){
        if(suppressClick){suppressClick=false;return;}
        base.OnMouseClick(e);Focus();string vm=VmAt(e.Location);if(vm!=null&&VmSelected!=null){focusedKey="vm:"+vm;focusedNetwork=-1;Invalidate();VmSelected(vm);}else SelectNetwork(NetworkAt(e.Location));
    }
    protected override void OnMouseCaptureChanged(EventArgs e){base.OnMouseCaptureChanged(e);if(dragKey!=null&&moved&&PlacementChanged!=null){suppressClick=true;PlacementChanged(Positions());}dragKey=null;moved=false;}
    protected override void Dispose(bool disposing){if(disposing)nodeTip.Dispose();base.Dispose(disposing);}
    void Box(Graphics g,Rectangle r,string key,string title,string subtitle,Color status,Font heading,Font detail,float scale){
        bool active=key==focusedKey,hover=key==hoverKey;
        Color surface=active?Theme.Selected:hover&&!Theme.HighContrast?Theme.Hover:Theme.Surface;
        Color line=active?Theme.Focus:hover?Theme.Link:Theme.Border;
        using(var path=Drawing.Rounded(r,(int)(Theme.ControlRadius*scale)))using(var fill=new SolidBrush(surface))using(var border=new Pen(line,(active?2:1)*dpiScale)){
            g.FillPath(fill,path);g.DrawPath(border,path);
        }
        if(active&&Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(r,-Px(4),-Px(4)),Theme.Focus,surface);
        int inset=Math.Min((int)(10*scale),r.Width/8),lineHeight=(int)(31*scale);
        var flags=TextFormatFlags.WordBreak|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding;
        int width=r.Width-2*inset;
        if(subtitle.Contains(" · не ")&&TextRenderer.MeasureText(g,subtitle,detail,Size.Empty,TextFormatFlags.NoPadding).Width>width)
            subtitle=subtitle.Replace(" · не ","\nНе ");
        var limit=new Size(width,Int32.MaxValue);
        int h1=Math.Min(lineHeight,TextRenderer.MeasureText(g,title,heading,limit,flags).Height);
        int h2=Math.Min(lineHeight,TextRenderer.MeasureText(g,subtitle,detail,limit,flags).Height);
        int gap=(int)(8*scale),y=r.Y+Math.Max(0,(r.Height-h1-gap-h2)/2);
        TextRenderer.DrawText(g,title,heading,new Rectangle(r.X+inset,y,width,h1),active?Theme.OnSelected:Theme.Text,flags);
        TextRenderer.DrawText(g,subtitle,detail,new Rectangle(r.X+inset,y+h1+gap,width,h2),active?Theme.OnSelected:status,flags);
    }
    static string PortCaption(string nic,object group,object port){
        if(J.B(port,"temporary"))return "NIC · "+J.S(port,"mac");
        if(group==null||J.S(port,"mode").Length==0)return nic;
        var ids=new HashSet<string>(J.A(J.V(port,"segments")).Select(Convert.ToString));
        var tags=J.A(J.V(group,"segments")).Where(seg=>ids.Contains(J.S(seg,"id"))).Select(seg=>J.N(seg,"vlan"));
        // The full names, access/trunk mode and port mapping are in the node tip.
        return "VLAN "+String.Join(",",tags)+" · "+nic;
    }
    object SwitchDiagnostic(object group){string id=J.S(group,"id");return J.A(J.V(overview,"network_diagnostics")).FirstOrDefault(item=>J.S(item,"id")==id);}
    static string SwitchCaption(object diag){if(diag==null)return "КОММУТАТОР · не проверен";string state=J.S(diag,"state");int online=J.A(J.V(diag,"members")).Count(item=>J.B(item,"connected")),total=J.A(J.V(diag,"members")).Length;
        return state=="connected"?"QEMU ПОДКЛЮЧЁН · "+online+"/"+total:state=="helper-ready"?"КОММУТАТОР ГОТОВ · "+online+"/"+total:state=="stopped"?"КОММУТАТОР ВЫКЛЮЧЕН":"СОСТОЯНИЕ НЕИЗВЕСТНО";}
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);var g=e.Graphics;g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var clip=e.ClipRectangle;
        if(Parent!=null&&IsHandleCreated)clip.Intersect(RectangleToClient(Parent.RectangleToScreen(Parent.ClientRectangle)));
        using(var fill=new SolidBrush(BackColor))g.FillRectangle(fill,clip);
        float scale=DiagramScale;int left=Px(16),right=Math.Max(left,ClientSize.Width-left-NodeWidth());
        if(ReferenceNetworkMode&&!Theme.HighContrast){
            int step=Math.Max(1,(int)(28*scale));
            using(var grid=new Pen(MotionPaint.Mix(BackColor,Theme.Line,.5F))){
                for(int x=Math.Max(0,clip.Left/step*step);x<clip.Right;x+=step)g.DrawLine(grid,x,clip.Top,x,clip.Bottom);
                for(int y=Math.Max(0,clip.Top/step*step);y<clip.Bottom;y+=step)g.DrawLine(grid,clip.Left,y,clip.Right,y);
            }
        }
        if(Focused&&ShowFocusCues&&focusedKey==null)ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-2,-2),Theme.Focus,BackColor);
        var nodes=new Dictionary<string,Rectangle>();
        for(int i=0;i<machines.Length;i++)nodes[machines[i]]=Node("vm:"+machines[i],0,i);
        var groups=new List<Tuple<string,string,Color,object[]>>();
        foreach(var group in switches){
            var diag=SwitchDiagnostic(group);string state=J.S(diag,"state");
            Color ink=state=="connected"||state=="helper-ready"?Theme.Green:diag==null||state=="stopped"?Theme.Muted:Theme.Yellow;
            var members=DiagramMembers(group,diag);
            groups.Add(Tuple.Create(J.S(group,"name"),SwitchCaption(diag),ink,members));
        }
        foreach(var group in multicast)groups.Add(Tuple.Create(J.S(group,"address")+":"+J.N(group,"port"),"MCAST · ОС НЕ ПРОВЕРЕНА",Theme.Yellow,J.A(J.V(group,"members"))));
        foreach(var link in links)groups.Add(Tuple.Create("TCP: "+J.S(J.V(link,"listen"),"vm")+" → "+J.S(J.V(link,"connect"),"vm"),"TCP · ОС НЕ ПРОВЕРЕНА",Theme.Link,new[]{J.V(link,"listen"),J.V(link,"connect")}));
        var lanes=new Dictionary<string,int>();
        var portLabels=new List<Tuple<string,Rectangle,Color>>();
        using(var portFont=UiTypography.Gdi(Math.Max(9*dpiScale,9.5F*scale),500)){
            int radius=Px(4),gap=Px(6),labelHeight=portFont.Height+Px(2);
            for(int i=0;i<groups.Count;i++){
                var group=groups[i];string key=NetworkKey(i);var box=Node(key,1,i);object diag=i<switches.Length?SwitchDiagnostic(switches[i]):null;
                bool selected=key==focusedKey;
                using(var pen=new Pen(selected?Theme.Focus:group.Item3,(selected?2.5F:1.5F)*dpiScale))for(int memberIndex=0;memberIndex<group.Item4.Length;memberIndex++){
                    var member=group.Item4[memberIndex];Rectangle vm;string vmName=J.S(member,"vm");if(!nodes.TryGetValue(vmName,out vm))continue;
                    int lane;lanes.TryGetValue(vmName,out lane);lanes[vmName]=lane+1;
                    int sourceY=Math.Min(vm.Bottom-gap,vm.Y+(int)((19+Math.Min(lane,3)*18)*scale));
                    int destY=box.Top+box.Height*(memberIndex+1)/(group.Item4.Length+1);
                    bool forward=vm.X<box.X;int sourceX=forward?vm.Right:vm.Left,destX=forward?box.Left:box.Right;
                    if(Math.Max(sourceY,destY)+labelHeight<clip.Top||Math.Min(sourceY,destY)-labelHeight>clip.Bottom)continue;
                    // Leave the label column clear of diagonals from later nodes.
                    int bend=sourceX+(destX-sourceX)*4/5;
                    g.DrawLine(pen,sourceX,sourceY,bend,sourceY);g.DrawLine(pen,bend,sourceY,destX,destY);
                    var name=J.S(member,"nic");
                    if(name.Length>0&&lane<4&&sourceY+labelHeight>=clip.Top&&sourceY-labelHeight<clip.Bottom){
                        var diagramLabel=PortCaption(name,i<switches.Length?switches[i]:null,member);
                        int available=Math.Abs(destX-sourceX)-3*gap;
                        int width=Math.Min(available,TextRenderer.MeasureText(g,diagramLabel,portFont).Width+gap);
                        if(width>=Px(18))portLabels.Add(Tuple.Create(diagramLabel,new Rectangle(forward?sourceX+gap:sourceX-width-gap,sourceY-labelHeight-Px(2),width,labelHeight),group.Item3));
                    }
                    if(diag!=null){
                        object port=J.A(J.V(diag,"members")).FirstOrDefault(item=>J.S(item,"vm")==vmName&&J.S(item,"nic")==name);
                        using(var dot=new SolidBrush(port==null?Theme.Muted:J.B(port,"connected")?Theme.Green:Theme.Red))g.FillEllipse(dot,destX-radius,destY-radius,2*radius,2*radius);
                    }
                }
            }
            // Paint labels after every link so crossings never strike through text.
            using(var backing=new SolidBrush(BackColor))foreach(var label in portLabels){
                g.FillRectangle(backing,label.Item2);
                TextRenderer.DrawText(g,label.Item1,portFont,label.Item2,label.Item3,TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);
            }
        }
        using(var heading=UiTypography.Gdi(12*scale,500))using(var detail=UiTypography.Gdi(10*scale)){
            if(!ReferenceNetworkMode){
                TextRenderer.DrawText(g,"ВИРТУАЛЬНЫЕ МАШИНЫ",detail,new Point(left,Px(18)),Theme.Muted);
                TextRenderer.DrawText(g,"СЕТИ И СОЕДИНЕНИЯ",detail,new Point(right,Px(18)),Theme.Muted);
                TextRenderer.DrawText(g,"Связь внутри гостевых ОС: не проверена",detail,new Point(left,diagramHeight-Px(26)),Theme.Muted);
            }
            foreach(var vm in nodes){
                if(!clip.IntersectsWith(vm.Value))continue;object row=vmRow==null?null:vmRow(vm.Key);bool missing=vmRow!=null&&row==null;
                object data=J.V(row,"data");int nics=J.A(J.V(data,"network_adapters")).Length;string state=J.S(J.V(overview,"members"),vm.Key);
                string subtitle=missing?"VM ОТСУТСТВУЕТ":state.Length>0?"VM · "+Theme.State(state):"VM · "+nics+" NIC · не проверена";
                Box(g,vm.Value,"vm:"+vm.Key,vm.Key,subtitle,missing?Theme.Red:state.Length>0?Theme.StateColor(state):Theme.Muted,heading,detail,scale);
            }
            for(int i=0;i<groups.Count;i++){
                var group=groups[i];string key=NetworkKey(i);var box=Node(key,1,i);if(!clip.IntersectsWith(box))continue;
                Box(g,box,key,group.Item1,group.Item2,group.Item3,heading,detail,scale);
            }
            if(groups.Count==0)TextRenderer.DrawText(g,"Соединения ещё не настроены.",detail,new Rectangle(right,Px(65),NodeWidth(),Px(60)),Theme.Muted,TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix);
        }
    }
}

sealed class StandNetworksWindow : MotionDialog {
    readonly Backend backend;readonly string stand;
    readonly ThemedSelector selector=Theme.Combo();readonly ThemedEditor text=Theme.Editor();
    readonly Label status=Theme.Label("Читаю состояние…",10,Theme.Muted);readonly Button refresh;
    object[] networks=new object[0];bool pending;
    public Func<Task<object>> StatusProvider {get;set;}
    static string Value(object row,string key){return Convert.ToString(J.V(row,key))??"0";}
    public static string Category(string value){
        switch(value){
            case "helper-ready":return "Коммутатор запущен";case "connected":return "QEMU подключён";
            case "stopped":return "Сеть выключена";case "unknown":return "Состояние не подтверждено";
            case "helper-start":return "Помощник не запустился";case "helper-unavailable":return "Помощник недоступен";
            case "port-unavailable":case "port-busy":return "Порт занят или недоступен";
            case "permission":return "Нет доступа";case "identity":case "owner-rejected":return "Владелец не подтверждён";
            case "protocol":return "Ошибка протокола";case "connection":case "connection-error":return "Нет подключения QEMU";
            case "nic-conflict":return "Адаптер используется повторно";case "mac-conflict":return "Конфликт MAC";
            case "missing-vm":return "VM отсутствует";case "missing-nic":return "Адаптер отсутствует";
            case "port-connected":return "Участник подключён";case "port-disconnected":return "Участник отключён";
            case "malformed-frame":case "partial-frame":return "Некорректный или неполный кадр";
            case "read-error-or-timeout":return "Ошибка чтения или тайм-аут кадра";
            case "queue-overflow":return "Очередь получателя переполнена";case "rate-limit":return "Превышен лимит отправителя";
            case "dhcp-server-conflict":return "В сегменте обнаружен второй DHCP-сервер";
            case "dhcp-lease-io-error":return "Не удалось записать аренду DHCPv4";
            default:return String.IsNullOrEmpty(value)?"Нет ошибок":value;
        }
    }
    public static string Describe(object network){
        var lines=new List<string>{J.S(network,"name"),Category(J.S(network,"state")),
            "Связь внутри гостевых ОС: не проверена.","", "Диагностика: "+Category(J.S(network,"category"))};
        if(!String.IsNullOrEmpty(J.S(network,"error")))lines.Add(J.S(network,"error"));
        foreach(var scope in J.A(J.V(network,"dhcp"))){
            int vlan=J.N(scope,"vlan");
            string area=vlan==0?"вся сеть":J.S(scope,"name")+" · VLAN "+vlan;
            string state=J.B(scope,"active")?("аренд "+J.N(scope,"leased")+" · предложено "+J.N(scope,"offered")+
                " · в карантине "+J.N(scope,"declined")):"сведения об арендах недоступны";
            lines.Add("DHCPv4 · "+area+" · "+state);
        }
        lines.Add(J.S(network,"advice"));lines.Add("");lines.Add("УЧАСТНИКИ");
        foreach(var member in J.A(J.V(network,"members"))){
            if(J.B(member,"temporary"))lines.Add("Временная карта до выключения ВМ · готовность гостя неизвестна");
            lines.Add(J.S(member,"vm")+" / "+J.S(member,"nic")+" · "+(J.B(member,"connected")?"QEMU подключён":"QEMU не подключён"));
            lines.Add("MAC: "+J.S(member,"mac","не задан")+" · "+J.S(member,"model")+" · порт: "+(J.N(member,"port")>0?Value(member,"port"):"не выделен"));
            lines.Add("Другие NAT-адаптеры: "+(J.A(J.V(member,"nat")).Length>0?String.Join(", ",J.A(J.V(member,"nat")).Select(Convert.ToString)):"нет"));
            if(!String.IsNullOrEmpty(J.S(member,"problem")))lines.Add("Проблема: "+Category(J.S(member,"problem")));lines.Add("");
        }
        var counters=J.V(network,"counters");lines.Add("СЧЁТЧИКИ КАДРОВ");
        lines.Add("Принято: "+Value(counters,"received")+" · отправлено: "+Value(counters,"sent")+" · отброшено: "+Value(counters,"dropped"));
        lines.Add("Отклонено подключений: "+Value(counters,"rejected")+" · изучено MAC: "+Value(counters,"learned"));
        lines.Add("Последнее событие (UTC): "+J.S(network,"last_event_utc","нет"));lines.Add("");lines.Add("ПОСЛЕДНИЕ СОБЫТИЯ · без содержимого пакетов");
        foreach(var entry in J.A(J.V(network,"events"))){int index=J.N(entry,"port_index",-1);lines.Add(J.S(entry,"time")+" · "+Category(J.S(entry,"category"))+(index>=0?" · участник "+(index+1):""));}
        return String.Join("\r\n",lines);
    }
    public StandNetworksWindow(Backend backend,string stand){
        this.backend=backend;this.stand=stand;Theme.Form(this,940,760);Text="Общие сети · диагностика";
        selector.AccessibleName="Выбрать общую сеть";selector.Dock=DockStyle.Top;selector.SelectedIndexChanged+=(s,e)=>Render();
        text.ReadOnly=true;text.Dock=DockStyle.Fill;text.AccessibleName="Состояние и счётчики общей сети";
        var body=new Panel{Dock=DockStyle.Fill,BackColor=Theme.Bg};body.Controls.Add(text);body.Controls.Add(selector);
        status.Dock=DockStyle.Top;status.AutoSize=true;body.Controls.Add(status);
        refresh=Theme.Button("Обновить",()=>Read());var buttons=Theme.Flow();buttons.Controls.Add(refresh);buttons.Controls.Add(Theme.Button("Закрыть",Close));
        Theme.AuxiliaryDialog(this,body,buttons,"Общие сети стенда","Только чтение. Окно не запускает и не выключает VM или коммутатор.");
        Shown+=(s,e)=>Read();
    }
    void Render(){text.Text=selector.SelectedIndex>=0&&selector.SelectedIndex<networks.Length?Describe(networks[selector.SelectedIndex]):"Общих сетей пока нет.";}
    async void Read(){
        if(pending||IsDisposed)return;pending=true;refresh.Enabled=false;
        try{
            Program.EnsureUiContext();
            object value=StatusProvider!=null?await StatusProvider():await Task.Run(()=>backend.Call("stand_overview",J.O("id",stand)));
            if(IsDisposed)return;int previous=selector.SelectedIndex;networks=J.A(J.V(value,"network_diagnostics"));selector.Items.Clear();
            foreach(var network in networks)selector.Items.Add(J.S(network,"name"));if(networks.Length>0)selector.SelectedIndex=Math.Min(Math.Max(0,previous),networks.Length-1);Render();
            status.Text="Снимок состояния на "+DateTime.Now.ToString("HH:mm:ss")+". Для повторной проверки нажми «Обновить».";
        }catch(Exception error){if(!IsDisposed){status.Text="Не удалось прочитать сеть. Повтори проверку или выполни сверку стенда.";text.Text=error.Message;}}
        finally{pending=false;if(!IsDisposed)refresh.Enabled=true;}
    }
}

sealed class LibraryModeSwitch : CheckBox {
    bool mouse,target;
    int hovered=-1;
    public LibraryModeSwitch(){AutoCheck=false;AutoSize=false;Size=new Size(153,40);BackColor=Theme.Bg;ForeColor=Theme.Text;SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);}
    protected override void OnCheckedChanged(EventArgs e){base.OnCheckedChanged(e);Invalidate();}
    protected override void OnMouseMove(MouseEventArgs e){base.OnMouseMove(e);int next=e.X<Width/2?0:1;if(next!=hovered){hovered=next;Invalidate();}}
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hovered=-1;Invalidate();}
    protected override void OnMouseDown(MouseEventArgs e){if(e.Button==MouseButtons.Left){mouse=true;target=e.X<Width/2;Invalidate();}base.OnMouseDown(e);}
    protected override void OnMouseUp(MouseEventArgs e){base.OnMouseUp(e);mouse=false;Invalidate();}
    protected override void OnClick(EventArgs e){Checked=mouse?target:!Checked;mouse=false;base.OnClick(e);}
    protected override void OnPaint(PaintEventArgs e){
        var g=e.Graphics;g.Clear(BackColor);if(Width<8||Height<8)return;
        g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        float scale=Math.Min(Width/153F,Height/40F);
        using(var frame=Drawing.Rounded(new Rectangle(0,0,Width-1,Height-1),(int)(Theme.ControlRadius*scale)))
        using(var pen=new Pen(Theme.HighContrast?Theme.Text:Theme.Line))g.DrawPath(pen,frame);
        int h=Math.Max(1,(int)(34*scale)),y=(Height-h)/2,pad=Math.Max(1,(int)(2*scale));
        var flags=TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPadding|TextFormatFlags.SingleLine;
        using(var font=UiTypography.Gdi(Math.Max(8,10*scale),500))for(int i=0;i<2;i++){
            var bounds=new Rectangle(i*Width/2+pad,y,Math.Max(1,Width/2-2*pad),h);
            bool active=Checked==(i==0);
            Color fill=active?Theme.Selected:Enabled&&i==hovered&&!Theme.HighContrast?(mouse?Theme.Pressed:Theme.Hover):BackColor;
            using(var path=Drawing.Rounded(bounds,(int)(Theme.ControlRadius*scale)))using(var brush=new SolidBrush(fill)){
                g.FillPath(brush,path);
                if(active&&Focused&&ShowFocusCues)using(var pen=new Pen(Theme.Focus,Math.Max(1,2*scale)))g.DrawPath(pen,path);
            }
            TextRenderer.DrawText(g,i==0?"Стенды":"Машины",font,bounds,!Enabled?Theme.Disabled:active?Theme.OnSelected:Theme.Muted,flags);
            if(active)using(var mark=new Pen(!Enabled?Theme.Disabled:Theme.HighContrast?Theme.OnSelected:Theme.Accent,Math.Max(1,2*scale)))
                g.DrawLine(mark,bounds.Left+bounds.Width/4,bounds.Bottom-2*pad,bounds.Right-bounds.Width/4,bounds.Bottom-2*pad);
        }
    }
}

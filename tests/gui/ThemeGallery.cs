using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

// Compile with tools.build.compile_program using the same manifest, fonts and
// .exe.config as VMManager. Usage: ThemeGallery output Light|Dark [all|main,edit,...] [scale]
// Run once per output directory. "scale" calls Control.Scale for layout stress
// tests only. It never changes Windows settings or replaces a native DPI run.
static class ThemeGallery {
    const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    const string Machine = "ubuntu-desktop";
    static string output;
    static float scale = 1;
    static HashSet<string> filter;
    static readonly HashSet<string> written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static int failures;
    static System.Threading.Timer timeout;
    static readonly Type appearance = typeof(Theme).Assembly.GetType("AppearanceDialog");

    static void Log(string message) {
        File.AppendAllText(Path.Combine(output,"gallery.log"), message + Environment.NewLine);
    }
    static bool Wanted(string name) { return filter == null || filter.Contains(name); }
    static void Scene(string names, Action render) {
        if (!names.Split(',').Any(Wanted)) return;
        Log("BEGIN " + names);
        timeout.Change(180000, -1);
        try { render(); }
        catch(Exception ex) { failures++; Log("FAIL " + names + " " + ex); }
        finally { timeout.Change(180000,-1); }
    }
    static T Field<T>(object instance, string name) {
        return (T)instance.GetType().GetField(name, Instance).GetValue(instance);
    }
    static void Call(object instance, string name, params object[] args) {
        instance.GetType().GetMethod(name, Instance).Invoke(instance, args);
    }
    static IEnumerable<Control> Children(Control parent) {
        foreach(Control child in parent.Controls) {
            yield return child;
            foreach(Control nested in Children(child)) yield return nested;
        }
    }
    static void Settle(int ms = 65) {
        var clock=Stopwatch.StartNew();
        do { Application.DoEvents(); System.Threading.Thread.Sleep(5); } while(clock.ElapsedMilliseconds<ms);
        Application.DoEvents();
    }
    static void Scale(Form form) {
        if(scale != 1F) form.Scale(new SizeF(scale,scale));
    }
    static void Show(Form form) {
        form.StartPosition=FormStartPosition.Manual;
        form.Location=new Point(-5000,-5000);
        Scale(form);
        form.Show();
        Settle();
    }
    static bool InsideViewport(Control control,Control root) {
        var rect=control.RectangleToScreen(control.ClientRectangle);
        if(rect.Width<20||rect.Height<10)return false;
        for(var parent=control.Parent;parent!=null;parent=parent.Parent){
            if(!parent.RectangleToScreen(parent.ClientRectangle).Contains(rect))return false;
            if(parent==root)return true;
        }
        return false;
    }
    static void Save(Control view, string name) {
        if(!Wanted(name)) return;
        Settle();
        if(!view.Visible || view.Width<2 || view.Height<2)
            throw new InvalidOperationException(name + " is not visible");
        var stage=Children(view).OfType<StateStage>().FirstOrDefault(c=>c.Visible);
        var titles=Children(view).OfType<ReferenceHeader>().Where(c=>c.Visible)
            .Select(c=>c.WhenPrepared()).ToArray();
        var clock=Stopwatch.StartNew();
        while((stage!=null && !stage.BackgroundReady || titles.Any(t=>!t.IsCompleted))
            && clock.ElapsedMilliseconds<4000) Settle(15);
        if(stage!=null && !stage.BackgroundReady)
            Log("WARN "+name+" background not ready "+stage.BackgroundError);
        if(titles.Any(t=>t.Status!=TaskStatus.RanToCompletion))
            Log("WARN "+name+" header not ready");
        if(name=="stand-plan") {
            var toggle=Field<CheckBox>(view,"standIncludeExisting");
            var grid=Children(view).OfType<UniformActionGrid>().First(c=>c.Visible);
            int bottom=grid.Controls.Cast<Control>().Where(c=>c.Visible)
                .Max(c=>c.PointToScreen(new Point(0,c.Height)).Y);
            int gap=toggle.PointToScreen(Point.Empty).Y-bottom;
            Log("METRIC stand-plan gap="+gap+" limit="+toggle.Height);
        }
        if(name=="port" || name=="trunk") {
            var fields=Children(view).OfType<ThemedSelector>().Where(c=>c.Visible).ToArray();
            if(fields.Length!=(name=="port"?2:1)||!fields.All(c=>InsideViewport(c,view)))
                throw new InvalidOperationException("VLAN port settings outside viewport");
            if(name=="trunk"&&!Children(view).OfType<CheckBox>().Any(c=>c.Visible&&InsideViewport(c,view)))
                throw new InvalidOperationException("Trunk checkboxes missing");
        }
        // Draw the real WinForms tree (including owner-drawn controls). Only
        // trim native nonclient chrome, never resize or recolour the image.
        using(var frame=new Bitmap(view.Width,view.Height,PixelFormat.Format32bppRgb)) {
            view.DrawToBitmap(frame,new Rectangle(Point.Empty,frame.Size));
            var form=view as Form;
            var bounds = form == null ? view.ClientRectangle :
                new Rectangle(form.PointToScreen(Point.Empty) - new Size(form.Location),form.ClientSize);
            if(!new Rectangle(Point.Empty,frame.Size).Contains(bounds))
                throw new InvalidOperationException("Client outside window " + bounds + " / " + frame.Size);
            using(var client=frame.Clone(bounds,PixelFormat.Format24bppRgb)) {
                client.Save(Path.Combine(output,name+".png"),ImageFormat.Png);
                Log(String.Format(CultureInfo.InvariantCulture,
                    "OK {0} {1} {2}x{3} DeviceDpi={4} Control.Scale={5:0.##}",name,view.GetType().Name,
                    client.Width,client.Height,view.DeviceDpi,scale));
            }
        }
        written.Add(name);
    }
    static void Dialog(string name, Func<Form> create) {
        Scene(name, () => {
            using(var form=create()) {
                Show(form);
                Save(form,name);
                form.Close();
            }
        });
    }

    // Invoke the real modal factory, then dismiss only the new child. Some
    // windows defer their opening until the backdrop has been composed.
    static void Modal(string name, Action open) {
        if(!Wanted(name))return;
        var owners=Application.OpenForms.Cast<Form>().ToArray();
        Exception error=null;
        using(var timer=new Timer { Interval=125 }) {
            timer.Tick+=(s,e)=>{
                var child=Application.OpenForms.Cast<Form>().LastOrDefault(f=>f.Visible&&!owners.Contains(f));
                if(child==null)return;
                timer.Stop();
                try {Scale(child);Save(child,name);}
                catch(Exception ex){error=ex;}
                finally {child.Close();}
            };
            timer.Start();
            open();
            var clock=Stopwatch.StartNew();
            while(timer.Enabled&&clock.ElapsedMilliseconds<4000)Settle(40);
            Settle(170);
            if(error!=null)throw error;
            if(!written.Contains(name))throw new InvalidOperationException("Missing dialog "+name);
        }
    }

    static void Service(MainWindow main) {
        Exception problem=null;
        bool captured=false;
        using(var timer=new Timer { Interval=110 }) {
            timer.Tick+=(s,e)=>{
                var service=Application.OpenForms.Cast<Form>().FirstOrDefault(f=>f!=main && f.Visible &&
                    Children(f).OfType<ReferenceServiceTile>().Any());
                if(service==null) return;
                timer.Stop();
                try {
                    Scale(service);
                    if(Children(service).OfType<ReferenceServiceTile>().Count()!=4)
                        throw new InvalidOperationException("Unexpected service tools");
                    Save(service,"service");
                    captured=true;
                } catch(Exception error) { problem=error; }
                finally { service.Close(); }
            };
            timer.Start();
            Call(main,"ShowService");
            Settle(160);
            if(problem!=null) throw problem;
            if(!captured) throw new InvalidOperationException("Service did not open");
        }
    }

    static void Library(MainWindow main) {
        Scene("empty",()=>{
            Call(main,"Fill",J.O("rows",new object[0],"mode","normal"));
            Save(main,"empty");
        });
        main.Demo();
        Settle(180);
        Scene("running",()=>Save(main,"running"));
        Scene("menu",()=>{
            var power=Field<Button>(main,"shutdownButton");
            power.PerformClick(); // Only opens the menu. Never invoke a menu item.
            var menu=Field<IContainer>(main,"uiComponents").Components.OfType<ContextMenuStrip>()
                .Single(x=>x.Visible);
            try { menu.Items[0].Select(); Save(menu,"menu"); }
            finally { menu.Close(); }
        });
        Scene("context",()=>{
            var menu=Field<ContextMenuStrip>(main,"machineMenu");
            menu.Show(main,new Point(200,120));
            try { menu.Items[1].Select(); Save(menu,"context"); }
            finally { menu.Close(); }
        });
        Action<string> state=value=>main.ApplyStates(J.O(Machine,value,"ubuntu-server","stopped","kali","paused","tails","stopped"));
        foreach(var item in new[]{"paused","error","main"}) {
            string name=item;
            if(name=="main" || Wanted(name)) state(name=="main"?"stopped":name);
            Scene(name,()=>Save(main,name));
        }
        Scene("minimum",()=>{
            var saved=main.Size;
            main.Size=main.MinimumSize;
            try {Save(main,"minimum");}
            finally {main.Size=saved;}
        });
        Scene("search",()=>{
            var input=Field<FieldInput>(main,"search");
            try { input.Focus(); input.Text="Ubuntu"; Save(main,"search"); }
            finally { input.Text=""; }
        });
        Scene("service",()=>Service(main));
        if(appearance!=null) Dialog("settings",()=>(Form)Activator.CreateInstance(appearance,true));
    }

    static object Fixture(MainWindow main) {
        object[] adapters={
            J.O("id","lan","model","virtio-net-pci","mac","52:54:00:AB:CD:01","type","user","net","10.0.2.0/24"),
            J.O("id","net1","model","e1000e","mac","52:54:00:AB:CD:02","type","tap","ifname","Ethernet-Lab-Office"),
            J.O("id","net2","model","rtl8139","mac","52:54:00:AB:CD:03","type","user","net","10.0.3.0/24")
        };
        var row=J.D(main.Row(Machine));
        var data=J.D(row["data"]);
        data["disk_path"]=@"C:\Demo\Лаборатория разработки\Машины\Ubuntu Desktop\ubuntu-desktop-system.qcow2";
        data["iso_path"]=@"C:\Demo\Дистрибутивы Linux\Ubuntu\ubuntu-24.04.1-desktop-amd64.iso";
        data["network_adapters"]=adapters;
        data["extra_args"]=new[]{"-device","usb-tablet"};
        row["network_view"]=J.O("adapters",adapters,"extra_args",data["extra_args"]);
        row["raw"]=J.Json().Serialize(data);
        return row;
    }
    static void Editors(MainWindow main,object row) {
        Scene("overview-network",()=>{
            main.ApplyStates(J.O(Machine,"stopped","ubuntu-server","stopped","kali","paused","tails","stopped"));
            var workspace=Field<WorkspaceTabs>(main,"workspace");
            workspace.SelectedIndex=1;
            try {Save(main,"overview-network");}
            finally {workspace.SelectedIndex=0;}
        });
        Scene("inspector",()=>{
            main.ApplyStates(J.O(Machine,"stopped","ubuntu-server","stopped","kali","paused","tails","stopped"));
            var disclosure=Children(main).OfType<ConfigurationDisclosure>().First(x=>x.Visible);
            Settle(250);
            Field<ToolStripDropDown>(disclosure,"popup").AutoClose=false;
            disclosure.Expanded=true;
            try { Save(Field<ToolStripDropDown>(disclosure,"popup"),"inspector"); }
            finally { disclosure.Expanded=false; }
        });
        Scene("create,create-1,create-2,create-3,create-4,create-5,create-6",()=>{
            using(var form=new CreateDialog(main,new object[0])){
                var defaults=LaunchSettingsUi.Defaults();
                form.launchSettings.Load(defaults,J.O("adapters",J.V(defaults,"network_adapters")));
                Show(form);
                var deck=Field<PageDeck>(form,"tabs");
                int index=0;
                foreach(var page in deck.Pages){
                    deck.SelectedPage=page;
                    Save(form,index==0?"create":"create-"+index);
                    index++;
                }
            }
        });
        Scene("invalid",()=>{
            using(var dialog=new CreateDialog(main,new object[0])){
                Show(dialog);
                var number=Children(dialog).OfType<NumberInput>().First(x=>x.Visible);
                number.Input.Text="999999999";
                Save(dialog,"invalid");
                dialog.Close();
            }
        });
        Scene("edit,network,extra,help,appearance,json,dropdown",()=>{
            using(var edit=new EditDialog(main,Machine,row)) {
                Field<LaunchSettingsUi>(edit,"launchSettings").Load(J.V(row,"data"),
                    J.O("adapters",J.V(J.V(row,"data"),"network_adapters")));
                Show(edit);
                var deck=Field<PageDeck>(edit,"tabs");
                Save(edit,"edit");
                Scene("preview",()=>{
                    if(appearance==null)throw new InvalidOperationException("No theme preview on the original baseline");
                    using(var preview=(Form)Activator.CreateInstance(appearance,true)){
                        Show(preview);
                        var choice=Children(preview).OfType<ThemedSelector>().Single();
                        int old=choice.SelectedIndex;
                        choice.SelectedIndex=old==0?1:0;
                        Settle();
                        choice.SelectedIndex=old;
                        preview.Close();
                    }
                    Save(edit,"preview");
                });
                Scene("dropdown",()=>{
                    var profile=Field<ThemedSelector>(edit,"profile");
                    profile.ShowChoices();
                    var popup=Field<ToolStripDropDown>(profile,"popup");
                    try { Save(popup,"dropdown"); }
                    finally { popup.Close(); }
                });
                Action<string,string> page=(name,title)=>{
                    if(!Wanted(name)) return;
                    deck.SelectedPage=deck.Pages.Single(p=>p.Text==title);
                    if(deck.SelectedPage.Text!=title) throw new InvalidOperationException(title);
                    Settle(90);
                    Save(edit,name);
                };
                page("network","Сеть");
                page("extra","Аргументы QEMU");
                page("help","Справка QEMU");
                page("appearance","Оформление");
                page("json","Конфигурация JSON");
                edit.Close();
            }
        });
        Dialog("adapter",()=>new NetworkAdapterDialog(J.A(J.V(J.V(row,"data"),"network_adapters"))[0]));
    }

    sealed class SampleCatalog : ISnapshotUiService {
        public readonly object Data=J.O("online",false,"vm_state","stopped","rows",new object[]{
            J.O("id","base","name","Чистая установка","date",1760000000,"kind","disk","state","ready"),
            J.O("id","work","parent","base","name","До обновления системы","date",1761000000,"kind","disk","state","ready"),
            J.O("id","ram","parent","work","name","Открыты инструменты разработчика","date",1762000000,"kind","ram","state","ready")
        });
        public bool Supports(string feature){return feature=="refresh"||feature=="create_live";}
        public Task<object> Load(){return Task.FromResult(Data);}
        public Task<object> Execute(SnapshotUiRequest request){throw new InvalidOperationException("Read-only demo");}
        public event Action<SnapshotUiProgress> Progress { add {} remove {} }
    }
    static void Tools(MainWindow main,object row) {
        Dialog("settings-theme",()=>new AppearanceDialog());
        Dialog("zip-restore",()=>new ZipRestoreDialog(null,null));
        Dialog("vbox-move",()=>new VBoxMoveDialog(null,null));
        foreach(string mode in new[]{"prepare","add","remove","recover","blocked"}){
            string network="Изолированная сеть B";
            Dialog("nic-"+mode,()=>new StandNicDialog(J.O("action",mode,"vm",Machine,"network",network,
                "mac","52:54:00:11:22:33","slot","rp1","warning","Проверь IP и подключение после операции.",
                "reason","Останови стенд и подготовь слот перед запуском.",
                "candidates",new[]{J.O("vm",Machine,"network",network,"choice",J.O("vm",Machine))})));
        }
        Modal("stand-export",()=>Call(main,"ShowStandReport",J.O("text","{\"definition\":{\"members\":[\"VM 1\"]},\"operations\":[]}","sha256",new string('a',64))));
        Dialog("logs",()=>new LogsWindow(main,Machine,true));
        Dialog("doctor",()=>new DoctorWindow(main,J.O("checks",new[]{
            J.O("scope","QEMU","state","ok","title","Версия движка","detail","QEMU доступен в демонстрационной среде."),
            J.O("scope","VM","state","warning","title","Оперативная память","detail","Выделено 8 ГБ.","advice","Проверь свободную память перед запуском."),
            J.O("scope","ISO","state","error","title","Образ для установки","detail","Файл не найден.","advice","Укажи новый путь к образу.")
        })));
        Dialog("support",()=>new SupportWindow(main,Machine,true));
        Dialog("faq",()=>new FaqWindow());
        Dialog("copies",()=>new TemplatesWindow(new object[]{
            J.O("id","demo","backup_name","Ubuntu · рабочая среда","original_vm_name",Machine,"created_utc","2026-07-14 12:45","parameters",J.V(row,"data"))
        },name=>{},()=>{},()=>{},()=>{}));
        Dialog("confirm",()=>new DeleteDialog(main,J.O("name",Machine,"remove_files",false,
            "kept",new object[]{new[]{"Диск","ubuntu-desktop-system.qcow2"},new[]{"ISO","ubuntu-24.04.1-desktop-amd64.iso"}})));
        Dialog("choice",()=>new ChoiceDialog("Выбор конфигурации",new[]{"Ubuntu Desktop","Ubuntu Server","Alpine Lab"}));
        Dialog("custom-icon",()=>new CustomDistroDialog(main.Visuals));
        Dialog("extended",()=>new ExtraArgsDialog("-device usb-tablet"));
        var catalog=new SampleCatalog();
        var entry=new SnapshotUiEntry(J.A(J.V(catalog.Data,"rows"))[0]);
        Dialog("snapshot-create",()=>new SnapshotOperationDialog(catalog,"create",null,catalog.Data));
        Dialog("snapshot-info",()=>new SnapshotInformationDialog("details",entry,catalog.Data));
        Dialog("snapshot-plan",()=>new SnapshotPlanDialog("Демонстрационный план\r\n\r\nUbuntu Desktop · Чистая установка\r\nДиск · ubuntu-desktop-system.qcow2"));
        foreach(var action in new[]{"delete","restore","edit","protect","schedule","recover","adopt"})
            Dialog("snapshot-"+action,()=>new SnapshotOperationDialog(catalog,action,entry,catalog.Data));
        Dialog("archive",()=>new SnapshotOperationDialog(catalog,"export",entry,catalog.Data));

        Dialog("snapshots",()=>new SnapshotsWindow(catalog,Machine,catalog.Data));
        Scene("progress",()=>{
            using(var operation=new ReferenceOperationWindow("Ubuntu Desktop",()=>Task.FromResult(0))) {
                Show(operation);
                operation.Progress(new SnapshotUiProgress { Phase="Проверка параметров",Done=1,Total=4 },true);
                operation.Progress(new SnapshotUiProgress { Phase="Сохранение состояния",Done=2,Total=4 },true);
                Save(operation,"progress");
                operation.Finish("completed","Готово");
                operation.Close();
            }
        });
    }

    static void Network(MainWindow main) {
        Dialog("profiles",()=>new LaunchProfileDialog(null,"auto",J.O("profiles",new[]{
            J.O("id","auto","label","Авто","description","Автоматический выбор ускорителя для этой машины.",
                "settings",J.O("accelerator","whpx","cpu","host"))
        })));
        Dialog("stand-progress",()=>new StandOperationWindow(null,"example"){
            StatusProvider=stop=>Task.FromResult<object>(J.O("state","running","phase","Ожидание готовности","current","Ubuntu",
                "events",new[]{J.O("vm","Debian","phase","Готово"),J.O("vm","Ubuntu","phase","Проверка состояния")}))
        });
        Dialog("stand-diagnostics",()=>new StandNetworksWindow(null,"example"){
            StatusProvider=()=>Task.FromResult<object>(J.O("network_diagnostics",new[]{
                J.O("name","Лаборатория","state","helper-ready","category","port-connected",
                    "dhcp",new[]{J.O("vlan",10,"name","Серверы","active",true,"leased",1)},
                    "members",new[]{J.O("vm","Ubuntu","nic","lan","model","virtio-net-pci","mac","52:54:00:00:01:02","connected",true)})
            }))
        });
        Scene("switch-setup,multicast",()=>{
            var members=new List<object>{J.O("vm",Machine,"nic","lan"),J.O("vm","ubuntu-server","nic","lan")};
            var networks=new List<object>{J.O("name","Лаборатория","address","239.192.2.12","port",24000,"members",members.ToArray())};
            foreach(bool isSwitch in new[]{true,false})
                Modal(isSwitch?"switch-setup":"multicast",()=>typeof(MainWindow).GetMethod("EditMulticast",Static).Invoke(null,
                    new object[]{main,networks,members,(Action)(()=>{}),0,isSwitch}));
        });
        var end=J.O("vm","Alpine Lab","nic","lan","name","Сегмент A");
        ThemedSelector selector;
        Dialog("prepare",()=>MainWindow.HotNetworkDialog(J.O("candidates",new[]{end}),out selector));
        Dialog("active",()=>MainWindow.HotNetworkDialog(J.O("endpoint",end,"mac","52:54:00:77:00:01",
            "choice","b","connected",true,"targets",new[]{J.O("id","a","name","Сегмент A"),J.O("id","b","name","Сегмент B")}),out selector));
        Scene("dhcp-error",()=>{
            var draft=J.O("mode","dhcp","subnet","10.38.1.0/24","server","10.38.1.1","pool_start","10.38.1.20","pool_end","10.38.1.10");
            using(var form=new StandIpv4Dialog("Сеть лаборатории · VLAN 10",draft)) {
                Show(form);
                Children(form).OfType<Button>().Single(b=>b.Text=="Применить к черновику").PerformClick();
                if(!Field<Label>(form,"error").Visible) throw new InvalidOperationException("Expected inline validation");
                Save(form,"dhcp-error");
                form.Close();
            }
        });
        Scene("topology,nic-diagram,vlan,segments,port,trunk,move",()=>{
            string[] names={"Ubuntu","Alpine","Debian"};
            var rows=names.Select((name,i)=>new { name, row=(object)J.O("data",J.O("network_adapters",new[]{
                J.O("id","lan","model","virtio-net-pci","type","user","mac","52:54:00:00:0"+i+":01"),
                J.O("id","net1","model","e1000e","type","user","mac","52:54:00:00:0"+i+":02")
            }))}).ToDictionary(x=>x.name,x=>x.row);
            string first=new string('a',32),second=new string('b',32);
            var group=J.O("id",new string('c',32),"name","LAN","segments",new[]{
                J.O("id",first,"name","Серверы","vlan",10),J.O("id",second,"name","Клиенты","vlan",20)
            },"members",names.Select(n=>J.O("vm",n,"nic","lan","mode","access","segments",new[]{n=="Debian"?second:first})).ToArray());
            var stand=J.O("id",new string('d',32),"name","Лаборатория","schema_version",5,"members",names,"order",names,
                "switches",new[]{group},"links",new object[0],"multicast",new object[0]);
            using(var form=new StandNetworkEditorWindow(stand,n=>rows[n],(window,data)=>{},liveMove:x=>{throw new InvalidOperationException("Read-only fixture");})) {
                Show(form);
                Save(form,"topology");
                if(Wanted("nic-diagram")){
                    var canvas=Field<StandTopologyCanvas>(form,"canvas");
                    canvas.ApplyStatus(J.O("network_diagnostics",new[]{J.O("id",J.S(group,"id"),"state","connected",
                        "members",J.A(J.V(group,"members")).Concat(new object[]{J.O("vm","Alpine","nic","rp1","mac","52:54:00:11:22:33","temporary",true,"connected",true)}).ToArray())}));
                    if(!canvas.NetworkDetails(0).Contains("до выключения")||!canvas.AccessibleDescription.Contains("rp1"))
                        throw new Exception("Missing temporary NIC on diagram");
                    Save(form,"nic-diagram");
                    canvas.ApplyStatus(null);
                }
                if(Wanted("vlan")||Wanted("segments")||Wanted("port")||Wanted("trunk")||Wanted("move")) {
                    Field<WorkspaceTabs>(form,"tabs").SelectedIndex=1;
                    Field<ThemedList>(form,"switchList").SelectedIndex=0;
                    Save(form,"vlan");
                    var port=J.A(J.V(group,"members"))[0];
                    Modal("segments",()=>Call(form,"EditVlanSegments"));
                    Modal("port",()=>Call(form,"EditVlanPort",group,port));
                    Modal("trunk",()=>Call(form,"EditVlanPort",group,J.O("vm","Debian","nic","lan","mode","trunk","segments",new[]{first,second})));
                    Modal("move",()=>Call(form,"MoveLiveVlan",group,port));
                }
                // Dispose the in-memory draft without invoking save/close prompts.
            }
        });
    }

    static void Configure(string root,string mode) {
        // Reflection allows the same harness to recapture the original light
        // baseline. Never silently substitute the light baseline for Dark.
        var init=typeof(Theme).GetMethod("Initialize",Static,null,new[]{typeof(string)},null);
        if(init==null) {
            if(!mode.Equals("Light",StringComparison.OrdinalIgnoreCase) || appearance!=null)
                throw new InvalidOperationException("Missing theme initializer");
            Log("Original light-only sources");
            return;
        }
        init.Invoke(null,new object[]{root});
        Type enumType=typeof(Theme).Assembly.GetType("ThemeMode",true);
        typeof(Theme).GetMethod("SetMode",Static,null,new[]{enumType},null)
            .Invoke(null,new[]{Enum.Parse(enumType,mode,true)});
        Log("Requested="+mode+" Bg="+ColorTranslator.ToHtml(Theme.Bg));
        if(appearance==null) throw new InvalidOperationException("Missing AppearanceDialog");
    }

    [STAThread] static int Main(string[] args) {
        if(args.Length<2) return 2;
        output=Path.GetFullPath(args[0]);
        Directory.CreateDirectory(output);
        var root=Path.Combine(Path.GetTempPath(),"QemuM-gallery-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            var culture=CultureInfo.GetCultureInfo("ru-RU");
            System.Threading.Thread.CurrentThread.CurrentCulture=culture;
            System.Threading.Thread.CurrentThread.CurrentUICulture=culture;
            if(args.Length>2 && args[2]!="" && args[2]!="all")
                filter=new HashSet<string>(args[2].Split(','),StringComparer.OrdinalIgnoreCase);
            if(args.Length>3) scale=Single.Parse(args[3],CultureInfo.InvariantCulture);
            if(!(scale>=0.5F && scale<=2.5F)) throw new ArgumentOutOfRangeException("scale");
            if(args[1]!="Light" && args[1]!="Dark") throw new ArgumentException("Expected Light or Dark");
            Environment.SetEnvironmentVariable("QEMUM_DATA_DIR",root);
            var app=new[]{Environment.GetEnvironmentVariable("QEMUM_APP_DIR"),Path.Combine(Environment.CurrentDirectory,"build","app"),AppDomain.CurrentDomain.BaseDirectory}
                .FirstOrDefault(path=>!String.IsNullOrEmpty(path)&&File.Exists(Path.Combine(path,"visual-assets","catalog.json")));
            if(app==null) throw new FileNotFoundException("Set QEMUM_APP_DIR to the isolated build/app with visual-assets");
            Environment.SetEnvironmentVariable("QEMUM_APP_DIR",Path.GetFullPath(app));
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Program.TestMode=true;
            Configure(root,args[1]);
            using(timeout=new System.Threading.Timer(_=>{Log("TIMEOUT");Environment.Exit(124);},null,180000,-1))
            using(var main=new MainWindow(root,null,true,false)) {
                Show(main);
                using(var desktop=Graphics.FromHwnd(IntPtr.Zero))
                using(var local=main.CreateGraphics()) {
                    var input=Field<FieldInput>(main,"search").Input;
                    Log("DPI root="+main.DeviceDpi+" desktop="+desktop.DpiY+" graphics="+local.DpiY+
                        " edit="+input.DeviceDpi+" font="+input.Font.Size+" "+input.Font.Unit);
                }
                Library(main);
                var row=Fixture(main);
                Editors(main,row);
                Tools(main,row);
                Network(main);
                Scene("nic-card,route-card,stand,stand-plan,stand-log,stand-copy,connections",()=>{
                    var id=new string('a',32);
                    var names=new[]{Machine,"ubuntu-server"};
                    var model=J.O("id",id,"name","Тестовая лаборатория","members",names,"order",names,
                                  "description","Ubuntu Desktop и Ubuntu Server","revision",1,"links",new object[0]);
                    Field<List<object>>(main,"stands").Add(model);
                    Field<HashSet<string>>(main,"expandedStands").Add(id);
                    typeof(MainWindow).GetField("restoreStand",Instance).SetValue(main,id);
                    Field<LibraryModeSwitch>(main,"libraryMode").Checked=true;
                    typeof(MainWindow).GetField("standError",Instance).SetValue(main,"");
                    Call(main,"RenderStands");
                    Save(main,"stand");
                    if(Wanted("nic-card")||Wanted("route-card")){
                        main.ApplyStates(J.O(Machine,"running","ubuntu-server","running"));
                        typeof(MainWindow).GetField("lastStateUtc",Instance).SetValue(main,DateTime.UtcNow);
                        typeof(MainWindow).GetField("nicMember",Instance).SetValue(main,Machine);
                        typeof(MainWindow).GetField("nicCaption",Instance).SetValue(main,"Карта до выключения");
                        Call(main,"PaintStandStatus");
                        Save(main,"nic-card");
                        typeof(MainWindow).GetField("nicMember",Instance).SetValue(main,null);
                        Call(main,"PresentRoute",J.O("choice","b","connected",true,"endpoint",J.O("nic","lan"),
                            "targets",new[]{J.O("id","b","name","Сегмент B")}));
                        Save(main,"route-card");
                        Call(main,"PresentRoute",(object)null);
                        main.ApplyStates(J.O(Machine,"stopped","ubuntu-server","stopped"));
                    }
                    Modal("stand-copy",()=>Call(main,"DuplicateStand",model));
                    Modal("connections",()=>Call(main,"EditStandTopology",model));
                    var tabs=Field<WorkspaceTabs>(main,"standTabs");
                    if(Wanted("stand-plan")){tabs.SelectedIndex=1;Save(main,"stand-plan");}
                    if(Wanted("stand-log")){tabs.SelectedIndex=2;Save(main,"stand-log");}
                });
                if(main.Backend!=null) throw new InvalidOperationException("Unexpected backend");
                main.Close();
            }
            if(filter!=null) foreach(var name in filter.Except(written,StringComparer.OrdinalIgnoreCase)) {
                failures++; Log("MISSING "+name);
            }
            Log("Saved="+written.Count+" Failures="+failures);
            return failures==0?0:1;
        } catch(Exception error) { Log("FATAL "+error); return 1; }
        finally { try { Directory.Delete(root,true); } catch(IOException) { Log("Temporary profile still in use"); } }
    }
}

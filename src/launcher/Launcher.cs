using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using QemuM.Update;

static class Launcher {
    [STAThread] static void Main(string[] args){
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        string root=AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        try{
            if(args.Length==0&&String.Equals(Path.GetFileName(Application.ExecutablePath),"QemuM-Refresh.exe",StringComparison.OrdinalIgnoreCase)){
                root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"QemuM Alpha");Core.NoLinks(root);
                if(!File.Exists(Path.Combine(root,"active.json")))throw new IOException("Стандартная установка QemuM не найдена. Для другой папки используй --check-updates --install-root <папка>.");
                Application.Run(new UpdateWindow(root));return;
            }
            if(args.Length==3&&args[0]=="--check-updates"&&args[1]=="--install-root"){
                root=Path.GetFullPath(args[2]);Core.NoLinks(root);
                if(!File.Exists(Path.Combine(root,"active.json")))throw new IOException("Не найдена установка QemuM.");
                Application.Run(new UpdateWindow(root));return;
            }
            if(args.Length==1&&args[0]=="--check-updates"){Application.Run(new UpdateWindow(root));return;}
            if(args.Length!=0)throw new IOException("Неизвестные параметры запуска.");
            Run(root);
        }catch(PackageDamage error){
            using(var dialog=new RecoveryDetails(error.Message+" Открой QemuM-Refresh.exe для восстановления.",error.Details,root))
                dialog.ShowDialog();
        }catch(Exception error){MessageBox.Show(error.Message,"QemuM",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }
    internal static void Run(string root){
        FileStream running;
        try{running=Core.Lock(root,"running.lock");}
        catch(IOException){MessageBox.Show("QemuM уже открыт. Переключись на его окно.","QemuM");return;}
        using(running){
            Process child;string ready,version;
            using(Core.Lock(root,"update.lock")){
                Core.RecoverRepair(root);
                var state=Core.Current(root);if(state==null)throw new IOException("Установка не завершена. Запусти установщик заново в новой папке.");
                version=state.current;
                string app=Path.Combine(root,"versions",version);var package=Core.VerifyDirectory(app,describeDamage:true);
                var runtime=Core.Read<RuntimeSettings>(Path.Combine(root,"runtime.json"));
                string data=Path.Combine(root,"data");Core.NoLinks(data);Directory.CreateDirectory(data);
                string health=Path.Combine(root,"health");Core.NoLinks(health);Directory.CreateDirectory(health);
                ready=Path.Combine(health,Guid.NewGuid().ToString("N")+".ready");
                var start=new ProcessStartInfo(Path.Combine(app,Core.Relative(package.entrypoint))){
                    UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=app
                };
                start.EnvironmentVariables["QEMUM_APP_DIR"]=app;
                start.EnvironmentVariables["QEMUM_DATA_DIR"]=data;
                start.EnvironmentVariables["QEMUM_INSTALL_DIR"]=root;
                start.EnvironmentVariables["QEMUM_READY_FILE"]=ready;
                if(package.requires_python){
                    string python=Path.IsPathRooted(runtime.python)?runtime.python:Path.Combine(root,runtime.python);
                    if(!File.Exists(python))throw new IOException("Python установки недоступен.");
                    start.EnvironmentVariables["QEMUM_PYTHON"]=python;
                }
                if(!String.IsNullOrEmpty(runtime.qemu_dir))start.EnvironmentVariables["PATH"]=runtime.qemu_dir+";"+Environment.GetEnvironmentVariable("PATH");
                try{child=Process.Start(start);}
                catch{Core.Rollback(root,version);throw;}
            }
            // Keep the run lock for the child's lifetime. Updates never terminate guests or the GUI.
            using(child){
                bool healthy=false;
                while(!child.WaitForExit(250)){if(File.Exists(ready))healthy=true;}
                healthy=healthy||File.Exists(ready);
                if(File.Exists(ready))File.Delete(ready);
                if(healthy){using(Core.Lock(root,"update.lock"))Core.CompleteRepair(root,version);}
                if(!healthy){
                    bool rolledBack;using(Core.Lock(root,"update.lock"))rolledBack=Core.Rollback(root,version);
                    MessageBox.Show(rolledBack?"Приложение завершилось до готовности. Возвращена предыдущая версия; открой QemuM снова.":
                        "Приложение завершилось до готовности. Предыдущей версии нет. Открой Issues проекта и укажи версию "+version+".","QemuM");
                }
            }
        }
    }
}

// The updater runs in its own process. Read only the active installation's
// preference, including when recovery is opened before the manager can start.
abstract class UpdateForm : Form {
    string dataRoot;
    Action refresh;
    bool applying;
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr handle,int attribute,ref int value,int size);
    protected void UsePalette(string root,Action update){
        dataRoot=Path.Combine(root??AppDomain.CurrentDomain.BaseDirectory,"data");
        refresh=update;
        ApplyPalette();
        HandleCreated+=(s,e)=>Caption();
        if(IsHandleCreated)Caption();
        var ownedIcon=Icon;
        Disposed+=(s,e)=>{if(ownedIcon!=null)ownedIcon.Dispose();};
    }
    void Caption(){
        if(!IsHandleCreated)return;
        try{
            int dark=Theme.IsDark&&!Theme.HighContrast?1:0;
            int background=Theme.HighContrast?-1:ColorTranslator.ToWin32(Theme.Bg);
            int text=Theme.HighContrast?-1:ColorTranslator.ToWin32(Theme.Text);
            int border=Theme.HighContrast?-1:ColorTranslator.ToWin32(Theme.Line);
            if(DwmSetWindowAttribute(Handle,20,ref dark,4)!=0)DwmSetWindowAttribute(Handle,19,ref dark,4);
            DwmSetWindowAttribute(Handle,35,ref background,4);
            DwmSetWindowAttribute(Handle,36,ref text,4);
            DwmSetWindowAttribute(Handle,34,ref border,4);
        }catch(DllNotFoundException){}catch(EntryPointNotFoundException){}
    }
    void ApplyPalette(){
        if(applying||refresh==null||Disposing||IsDisposed)return;
        applying=true;
        try {
            Theme.LoadPalette(dataRoot);
            BackColor=Theme.Bg;ForeColor=Theme.Text;
            refresh();
            Caption();
            Invalidate(true);
        } finally {applying=false;}
    }
    protected override void WndProc(ref Message message){
        base.WndProc(ref message);
        // WM_SETTINGCHANGE, WM_SYSCOLORCHANGE and WM_THEMECHANGED arrive on the UI thread.
        if(message.Msg==0x1A||message.Msg==0x15||message.Msg==0x31A)ApplyPalette();
    }
    protected static void Actions(FlowLayoutPanel footer,Button primary){
        footer.BackColor=Theme.Surface;
        foreach(Button button in footer.Controls){
            button.ForeColor=button==primary?Theme.OnAccent:Theme.Text;
            button.BackColor=button==primary?Theme.Accent:Theme.ButtonFill;
        }
    }
}

sealed class RecoveryDetails : UpdateForm {
    public RecoveryDetails(string summary,string details,string root=null){
        BootstrapUI.Style(this,"Диагностика установки QemuM",320);
        var body=new Panel{Dock=DockStyle.Fill,Padding=new Padding(16,14,16,12)};
        var text=new TextBox{ReadOnly=true,Multiline=true,Dock=DockStyle.Fill,ScrollBars=ScrollBars.None,
            WordWrap=true,BorderStyle=BorderStyle.None,BackColor=BootstrapUI.Field,Font=UiTypography.Make(11),
            Text=summary+(String.IsNullOrEmpty(details)?"":Environment.NewLine+Environment.NewLine+details)};
        var viewport=new Panel{Dock=DockStyle.Fill,Padding=new Padding(12)};
        viewport.Controls.Add(text);body.Controls.Add(viewport);
        var copy=BootstrapUI.Button("Копировать",true);
        text.SizeChanged+=(sender,args)=>{
            if(text.Width<=0 || text.Height<=0)return;
            var size=TextRenderer.MeasureText(text.Text,text.Font,new Size(text.Width,Int32.MaxValue),TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix);
            var bars=size.Height>=text.Height?ScrollBars.Vertical:ScrollBars.None;
            if(text.ScrollBars!=bars)text.ScrollBars=bars;
        };
        Shown+=(sender,args)=>{text.Select(0,0);copy.Focus();};
        var close=BootstrapUI.Button("Закрыть");
        copy.Click+=(sender,args)=>{
            try{Clipboard.SetText(text.Text);}
            catch(ExternalException){text.Focus();text.SelectAll();}
        };
        close.Click+=(sender,args)=>Close();
        CancelButton=close;
        Controls.Add(body);
        var footer=BootstrapUI.Buttons(copy,close);
        Controls.Add(footer);
        UsePalette(root,()=>{
            body.BackColor=Theme.Bg;
            viewport.BackColor=text.BackColor=Theme.Field;text.ForeColor=Theme.Text;
            Actions(footer,copy);
        });
    }
}

sealed class UpdateWindow : UpdateForm {
    readonly string root;
    readonly string bootstrapSource;
    readonly Func<string,Feed> findFeed;
    readonly Action<Feed,string,Action<long,long?>> download;
    readonly Func<IWin32Window,string,bool> confirm;
    readonly Label status=new Label{Dock=DockStyle.Fill,AutoSize=false,ForeColor=BootstrapUI.Muted};
    readonly Button check=BootstrapUI.Button("Проверить");
    readonly Button install=BootstrapUI.Button("Установить обновление",true);
    readonly Button close=BootstrapUI.Button("Закрыть");
    readonly Label installed=BootstrapUI.Label("Канал Alpha · проверка по запросу",10);
    readonly LinkLabel details=new LinkLabel{Text="Подробности…",Dock=DockStyle.Bottom,Height=24,Visible=false,
        LinkColor=BootstrapUI.Text,ActiveLinkColor=BootstrapUI.Accent};
    readonly ComponentProgress progress=new ComponentProgress("Пакет приложения"){Dock=DockStyle.Fill};
    readonly Panel progressHost=new Panel{Dock=DockStyle.Bottom,Height=104,Padding=new Padding(0,12,0,0),Visible=false};
    Feed feed;InstallationInspection inspection;string work,cachedPackage;bool busy,updateInstalled;
    public UpdateWindow(string root,bool autoCheck=true):this(root,autoCheck,Application.ExecutablePath,
        work=>Core.Latest(work),(feed,path,report)=>Core.Download(feed.url,path,128*1024*1024,false,report),
        (owner,text)=>MessageBox.Show(owner,text,"QemuM",MessageBoxButtons.OKCancel)==DialogResult.OK){}
    internal UpdateWindow(string root,bool autoCheck,string bootstrapSource,Func<string,Feed> findFeed,
        Action<Feed,string,Action<long,long?>> download,Func<IWin32Window,string,bool> confirm){
        this.bootstrapSource=bootstrapSource;
        this.findFeed=findFeed;
        this.download=download;
        this.confirm=confirm;
        this.root=root;BootstrapUI.Style(this,"Обновления QemuM · Alpha",430);ClientSize=new Size(660,430);MinimumSize=SizeFromClientSize(new Size(660,430));MaximizeBox=false;install.Enabled=false;
        var body=new Panel{Dock=DockStyle.Fill,Padding=new Padding(16,14,16,10)};
        var header=BootstrapUI.Header("Обновления",true);
        status.BackColor=BootstrapUI.Panel;status.Padding=Padding.Empty;status.Font=UiTypography.Make(12);status.Text="Нажми «Проверить», чтобы найти новую сборку.";
        installed.Dock=DockStyle.Top;installed.AutoSize=false;installed.Height=38;installed.ForeColor=BootstrapUI.Muted;installed.Font=UiTypography.Make(10.5F);installed.TextAlign=ContentAlignment.MiddleLeft;
        var message=new BootstrapCard{Dock=DockStyle.Fill,Padding=new Padding(18)};
        message.Controls.Add(status);message.Controls.Add(details);
        details.LinkClicked+=(sender,args)=>{
            var damage=inspection==null?null:inspection.Damage;
            if(damage!=null)using(var dialog=new RecoveryDetails(damage.Message,damage.Details,root))dialog.ShowDialog(this);
        };
        foreach(var button in new[]{check,install,close})button.Font=UiTypography.Make(10.5F,500);
        progressHost.Controls.Add(progress);
        body.Controls.Add(message);body.Controls.Add(progressHost);body.Controls.Add(installed);body.Controls.Add(header);
        var footer=BootstrapUI.Buttons(check,install,close);footer.Padding=new Padding(16,12,16,12);footer.Height=68;
        Controls.Add(body);Controls.Add(footer);
        UsePalette(root,()=>{
            body.BackColor=header.BackColor=progressHost.BackColor=Theme.Bg;
            installed.ForeColor=Theme.Muted;
            message.BackColor=status.BackColor=details.BackColor=Theme.Panel;
            status.ForeColor=Theme.Text;
            details.LinkColor=details.VisitedLinkColor=Theme.Link;details.ActiveLinkColor=Theme.Focus;
            progress.ApplyUpdatePalette();
            Actions(footer,install);
        });
        close.Click+=(sender,args)=>Close();
        check.Click+=(sender,args)=>Check();install.Click+=(sender,args)=>{if(updateInstalled)LaunchManager();else Install();};
        if(autoCheck)Shown+=(sender,args)=>Check();FormClosing+=(sender,args)=>{if(busy)args.Cancel=true;};
    }
    async void Check(){
        if(busy)return;
        busy=true;updateInstalled=false;feed=null;inspection=null;cachedPackage=null;AcceptButton=null;
        details.Visible=progressHost.Visible=false;check.Enabled=install.Enabled=false;
        install.Text="Установить обновление";status.Text="Проверяю файлы установки…";
        try{
            inspection=await Task.Run(()=>Core.InspectInstallation(root));
            var local=inspection.Package;
            var damage=inspection.Damage;
            installed.Text=local==null?"Канал Alpha":"Установлена "+Core.Display(local.version,local.build)+" · канал Alpha";
            details.Visible=damage!=null&&!String.IsNullOrEmpty(damage.Details);
            if(inspection.ResumeId!=null){
                installed.Text="Начато восстановление "+Core.Display(local.version,local.build);
                status.Text=damage.Message+" Подготовленный пакет уже находится на диске.";
                install.Text="Восстановить установку";install.Enabled=true;
                return;
            }
            if(damage!=null){
                Feed embedded=await Task.Run(()=>FindSetupPackage(root,local));
                if(embedded!=null){
                    feed=embedded;cachedPackage=Path.Combine(root,"downloads","app.zip");
                    status.Text=damage.Message+"\n\nПроверенный пакет доступен на этом компьютере. Прежняя папка и данные VM сохранятся.";
                    install.Text="Восстановить установку";install.Enabled=true;
                    return;
                }
            }
            status.Text=damage==null?"Проверяю обновления GitHub…":damage.Message+" Ищу пакет восстановления…";
            var available=await Task.Run(()=>{
                work=Path.Combine(root,"downloads",Guid.NewGuid().ToString("N"));
                Core.NoLinks(work);Directory.CreateDirectory(work);
                return findFeed(work);
            });
            if(available!=null)Core.ValidateFeed(available);
            feed=available;
            if(damage!=null){
                install.Text="Восстановить установку";
                install.Enabled=feed!=null&&feed.version==local.version&&feed.build>=local.build&&feed.min_launcher_protocol<=Core.Protocol;
                status.Text=damage.Message+"\n\n"+(install.Enabled?
                    "Доступен проверяемый пакет. Прежняя папка и данные VM сохранятся.":
                    "Подходящий пакет восстановления для "+Core.Display(local.version,local.build)+" недоступен.");
                return;
            }
            if(feed==null)status.Text="Опубликованных обновлений alpha пока нет.";
            else if(local!=null&&Core.CompareBuild(feed.version,feed.build,local.version,local.build)<0)status.Text="Локальная сборка новее опубликованной: "+Core.Display(local.version,local.build);
            else if(feed.min_launcher_protocol>Core.Protocol||feed.min_launcher_protocol<1)
                status.Text="Версия "+feed.version+" требует нового установщика. Открой Releases проекта.";
            else{bool same=local!=null&&Core.CompareBuild(feed.version,feed.build,local.version,local.build)==0;install.Text=same?"Переустановить сборку":"Установить обновление";status.Text=same?"Установлена "+Core.Display(local.version,local.build)+". Можно сверить пакет с GitHub и переустановить сборку.\n\nПрежние файлы программы сохранятся. Данные VM не заменяются. Перед действием закрой менеджер.":"Доступна "+Core.Display(feed.version,feed.build)+".\n\nПеред установкой закрой окно менеджера. Работающие VM продолжат работу. Прежние файлы программы сохранятся.";install.Enabled=true;}
        }catch(Exception error){
            var damage=inspection==null?null:inspection.Damage;
            status.Text=(damage==null?"":damage.Message+"\n\n")+"Проверка не завершена: "+error.Message;
        }
        finally{busy=false;check.Enabled=true;}
    }
    static Feed FindSetupPackage(string root,Package local){
        // Only the feed compiled into this trusted executable can authorize
        // using the retained installer archive without contacting GitHub.
        using(var resource=Assembly.GetExecutingAssembly().GetManifestResourceStream("QemuM.SetupRecoveryFeed")){
            if(resource==null)return null;
            Feed pinned;
            using(var reader=new StreamReader(resource))pinned=new JavaScriptSerializer().Deserialize<Feed>(reader.ReadToEnd());
            Core.ValidateFeed(pinned);
            if(pinned.version!=local.version||pinned.build<local.build||pinned.min_launcher_protocol>Core.Protocol)return null;
            string package=Path.Combine(root,"downloads","app.zip");
            try{
                Core.NoLinks(package);
                var info=new FileInfo(package);
                return info.Exists&&info.Length<=128L*1024*1024&&Core.Hash(package)==pinned.sha256?pinned:null;
            }catch(IOException){return null;}
            catch(UnauthorizedAccessException){return null;}
        }
    }
    async void Install(){
        if(busy||!install.Enabled||inspection==null)return;
        bool repair=inspection.Damage!=null;
        string resumeId=inspection.ResumeId;
        var selected=feed;
        string retainedPackage=cachedPackage;
        string confirmation;
        if(repair){
            var current=inspection.Package;
            string saved=resumeId==null?Path.Combine(root,"repairs"):Path.Combine(root,"repairs",resumeId,"damaged");
            confirmation="Восстановить "+Core.Display(current.version,current.build)+"?\n\n"+
                "Папка программы будет заменена проверенной копией. Прежняя папка сохранится здесь:\n"+saved+
                "\n\nДанные VM сохранятся. Закрой менеджер перед продолжением.";
        }else{
            confirmation="Установить "+Core.Display(selected.version,selected.build)+"? Закрой менеджер перед продолжением.";
        }
        if(!confirm(this,confirmation))return;
        busy=true;check.Enabled=install.Enabled=false;
        close.Enabled=false;
        details.Visible=false;
        try{
            Feed completed;
            using(UpdateLock("running.lock","Менеджер QemuM ещё открыт или завершает работу. Закрой его и повтори установку."))using(UpdateLock("update.lock","Другая установка обновления ещё выполняется. Дождись её завершения.")){
                if(!repair)Core.RecoverRepair(root);
                status.Text=resumeId!=null?"Проверяю подготовленный пакет…":retainedPackage!=null?
                    "Проверяю сохранённый пакет…":"Скачиваю и проверяю пакет…";
                progressHost.Visible=true;
                var updates=new Progress<InstallProgress>(item=>progress.Report(item.Phase,item.Done,item.Total));
                IProgress<InstallProgress> reporter=updates;
                completed=await Task.Run(()=>{
                    if(resumeId!=null){
                        var resumed=Core.ResumeDamagedVersionLocked(root,resumeId);
                        return new Feed{version=resumed.version,build=resumed.build};
                    }
                    Core.ValidateFeed(selected);
                    string zip=retainedPackage;
                    if(zip==null){
                        zip=Path.Combine(work,Guid.NewGuid().ToString("N")+".zip");
                        download(selected,zip,(done,total)=>reporter.Report(new InstallProgress("QemuM","Загрузка",done,total)));
                    }else Core.NoLinks(zip);
                    reporter.Report(new InstallProgress("QemuM","Проверка SHA-256"));
                    if(repair){
                        Core.RepairDamagedVersionLocked(root,zip,selected,
                            (done,total)=>reporter.Report(new InstallProgress("QemuM","Восстановление",done,total)),bootstrapSource);
                        return selected;
                    }
                    var current=Core.Current(root);
                    if(current!=null){var local=Core.Read<Package>(Path.Combine(root,"versions",current.current,"package.json"));if(Core.CompareBuild(selected.version,selected.build,local.version,local.build)<0)throw new IOException("Обновление устарело. Проверь наличие новой сборки ещё раз.");}
                    if(current!=null&&current.current==selected.version){Core.RefreshBootstrap(root,bootstrapSource);Core.RepairSameVersion(root,zip,selected.sha256,(done,total)=>reporter.Report(new InstallProgress("QemuM","Установка сборки",done,total)),selected);return selected;}
                    var package=Core.Stage(zip,selected.sha256,root,(done,total)=>reporter.Report(new InstallProgress("QemuM","Распаковка",done,total)));
                    Core.MatchFeed(package,selected);
                    string bootstrapHash;
                    if(package.files.TryGetValue("QemuM.Update.exe",out bootstrapHash))Core.RefreshBootstrap(root,Path.Combine(root,"versions",package.version,"QemuM.Update.exe"),bootstrapHash);
                    Core.Activate(root,package);
                    return selected;
                });
            }
            progress.Report("Готово",1,1);
            UpdateComplete(completed,repair);
        }catch(Exception error){
            progressHost.Visible=false;
            status.Text=(repair?"Восстановление не завершено.":"Обновление не установлено.")+"\n\n"+error.Message;
            details.Visible=repair&&!String.IsNullOrEmpty(inspection.Damage.Details);
            install.Enabled=true;
        }finally{busy=false;check.Enabled=true;close.Enabled=true;}
    }
    internal void UpdateComplete(Feed updated,bool repaired=false){
        installed.Text="Установлена "+Core.Display(updated.version,updated.build)+" · канал Alpha";
        updateInstalled=true;install.Text="Запустить менеджер";install.Enabled=true;
        status.Text=(repaired?"Восстановлена ":"Установлена ")+Core.Display(updated.version,updated.build)+". Можно запустить менеджер.";
        AcceptButton=install;
    }
    internal ProcessStartInfo ManagerStartInfo(){
        Core.NoLinks(root);
        string launcher=Path.Combine(root,"QemuM.exe");Core.NoLinks(launcher);
        if(!File.Exists(launcher))throw new IOException("Не найден QemuM.exe в папке установки.");
        return new ProcessStartInfo(launcher){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=root};
    }
    void LaunchManager(){
        if(busy||!updateInstalled)return;
        install.Enabled=false;
        try{Process.Start(ManagerStartInfo());Close();}
        catch(Exception error){status.Text="Не удалось запустить менеджер: "+error.Message;install.Enabled=true;}
    }
    FileStream UpdateLock(string name,string message){try{return Core.Lock(root,name);}catch(IOException error){throw new IOException(message,error);}}
}

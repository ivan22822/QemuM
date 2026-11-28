using System;
using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using QemuM.Update;

static class BootstrapTests {
    [STAThread]static int Main(string[] args){
        string self=Application.ExecutablePath;
        if(Path.GetFileName(self)=="App.exe"){
            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("QEMUM_DATA_DIR"),"fixture-ready.txt"),"READY");
            File.WriteAllText(Environment.GetEnvironmentVariable("QEMUM_READY_FILE"),"fixture");
            return 0;
        }
        if(Path.GetFileName(self)=="QemuM.exe"){
            string root=Path.GetDirectoryName(self);
            try{Launcher.Run(root);return 0;}
            catch(Exception error){File.WriteAllText(Path.Combine(root,"fixture-launch-error.txt"),error.ToString());return 1;}
        }
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        try{
            using(var setup=new SetupWindow()){
                setup.StartPosition=FormStartPosition.Manual;setup.Location=new Point(-2400,-1600);setup.Show();Application.DoEvents();
                Save(setup,Path.Combine(args[0],"setup-progress.png"));
                setup.Close();
            }
            using(var update=new UpdateWindow(args[1],false)){
                update.StartPosition=FormStartPosition.Manual;update.Location=new Point(-2400,-1600);update.Show();Application.DoEvents();
                foreach(var button in update.Controls.OfType<FlowLayoutPanel>().SelectMany(flow=>flow.Controls.OfType<Button>())){
                    if(!button.Parent.ClientRectangle.Contains(button.Bounds))throw new Exception("Updater footer buttons must fit the window.");
                }
                if(update.ClientSize.Width>680||update.ClientSize.Height>450)throw new Exception("Updater must remain compact at standard DPI.");
                if(!update.Controls.Cast<Control>().SelectMany(control=>AllControls(control)).OfType<BootstrapCard>().Any())throw new Exception("Updater status requires a rounded card.");
                Save(update,Path.Combine(args[0],"update-design.png"));
                var action=update.Controls.OfType<FlowLayoutPanel>().SelectMany(flow=>flow.Controls.OfType<Button>()).Single(button=>button.Text=="Установить обновление");
                if(action.Enabled)throw new Exception("Launch must not be offered before an update succeeds.");
                var progress=AllControls(update).OfType<ComponentProgress>().Single();
                progress.Parent.Visible=true;progress.Report("Готово",1,1);
                update.UpdateComplete(new QemuM.Update.Feed{version="0.1.0-alpha.7",build=3});
                Application.DoEvents();
                if(action.Text!="Запустить менеджер"||!action.Enabled||update.AcceptButton!=action)throw new Exception("Successful update must offer launch as the default action.");
                if(!action.Parent.ClientRectangle.Contains(action.Bounds))throw new Exception("Launch button must fit the updater footer.");
                var message=AllControls(update).OfType<BootstrapCard>().Single();
                int gap=progress.PointToScreen(Point.Empty).Y-message.PointToScreen(new Point(0,message.Height)).Y;
                if(gap<12)throw new Exception("Message and progress cards require a visible gap.");
                var status=message.Controls.OfType<Label>().Single(label=>!(label is LinkLabel));
                var needed=TextRenderer.MeasureText(status.Text,status.Font,new Size(status.Width,int.MaxValue),TextFormatFlags.WordBreak);
                if(needed.Height>status.Height)throw new Exception("Post-update message must fit above the progress card.");
                var footer=action.Parent;
                if(footer.Padding.Left!=message.PointToScreen(Point.Empty).X-update.PointToScreen(Point.Empty).X)throw new Exception("Footer actions must align with the content cards.");
                Save(update,Path.Combine(args[0],"update-success-design.png"));
                bool missing=false;try{update.ManagerStartInfo();}catch(IOException){missing=true;}
                if(!missing)throw new Exception("Missing installation loader must be rejected.");
                action.PerformClick();
                if(update.IsDisposed||!action.Enabled)throw new Exception("Failed launch must keep the updater open for retry.");
                Save(update,Path.Combine(args[0],"update-complete-design.png"));update.Close();
            }
            using(var component=new ComponentProgress("Python")){
                component.Report("Загрузка",50,100);component.Report("Проверка");component.Report("Готово",1,1);
            }
            using(var parent=new Panel{BackColor=BootstrapUI.Bg})using(var button=BootstrapUI.Button("Установить обновление",true)){
                parent.Controls.Add(button);button.Size=new Size(220,44);
                foreach(bool enabled in new[]{true,false}){
                    button.Enabled=enabled;using(var image=new Bitmap(button.Width,button.Height)){
                        button.DrawToBitmap(image,button.ClientRectangle);
                        if(image.GetPixel(0,button.Height-1).ToArgb()!=parent.BackColor.ToArgb())throw new Exception("Updater button corners must match the surrounding background.");
                    }
                }
            }
            TestRecovery(args[1],self);
            File.WriteAllText(Path.Combine(args[0],"bootstrap-results.json"),"{\"passed\":9,\"recovery\":\"passed\"}");return 0;
        }catch(Exception error){File.WriteAllText(Path.Combine(args[0],"bootstrap-error.txt"),error.ToString());return 1;}
    }
    const string Version="0.1.0-alpha.7";
    static void Require(bool condition,string message){if(!condition)throw new InvalidOperationException(message);}
    static void WaitFor(Func<bool> ready,string reason){
        var time=Stopwatch.StartNew();
        while(time.ElapsedMilliseconds<15000){
            Application.DoEvents();
            if(ready())return;
            Thread.Sleep(10);
        }
        throw new TimeoutException(reason);
    }
    static Button FindButton(Form form,string text){
        return AllControls(form).OfType<Button>().Single(button=>button.Text==text);
    }
    static string WindowStatus(Form form){
        return AllControls(form).OfType<BootstrapCard>().Single().Controls.OfType<Label>().Single(label=>!(label is LinkLabel)).Text;
    }
    static void ShowOffscreen(Form form){
        form.StartPosition=FormStartPosition.Manual;
        form.Location=new Point(-2400,-1600);
        form.Show();
        Application.DoEvents();
    }
    static string FixturePackage(string root,string application,int build){
        string path=Path.Combine(root,"fixture-"+build+".zip");
        var package=new Package{schema=1,min_launcher_protocol=1,version=Version,build=build,channel="alpha",
            entrypoint="App.exe",files=new System.Collections.Generic.Dictionary<string,string>{{"App.exe",Core.Hash(application)}}};
        using(var archive=ZipFile.Open(path,ZipArchiveMode.Create)){
            archive.CreateEntryFromFile(application,"App.exe");
            using(var manifest=new StreamWriter(archive.CreateEntry("package.json").Open(),new System.Text.UTF8Encoding(false)))
                manifest.Write(new JavaScriptSerializer().Serialize(package));
        }
        return path;
    }
    static void TestRecovery(string parent,string launcher){
        string root=Path.Combine(parent,"repair with spaces "+Guid.NewGuid().ToString("N").Substring(0,8));
        Directory.CreateDirectory(root);
        string installedZip=FixturePackage(root,launcher,5),availableZip=FixturePackage(root,launcher,6);
        Core.Activate(root,Core.Stage(installedZip,Core.Hash(installedZip),root));
        Core.AtomicJson(Path.Combine(root,"runtime.json"),new RuntimeSettings());
        string oldLauncher=Path.Combine(root,"QemuM.exe");
        File.WriteAllText(oldLauncher,"PREVIOUS LOADER");
        string data=Path.Combine(root,"data");
        Directory.CreateDirectory(data);
        string sentinel=Path.Combine(data,"fixture-disk.txt");
        File.WriteAllText(sentinel,"KEEP VM DATA");
        string extra=Path.Combine(root,"versions",Version,"stand-library-ui.json");
        File.WriteAllText(extra,"KEEP EXTRA FILE");
        string journal=Path.Combine(root,"repair.json");
        try{Launcher.Run(root);throw new Exception("Expected start to refuse the damaged directory");}
        catch(PackageDamage error){
            Require(error.Message.Contains("лишние")&&error.Details.Contains("stand-library-ui.json")&&!error.Details.Contains(root),
                "Launcher must diagnose the category and relative path");
        }
        var feed=new Feed{schema=1,min_launcher_protocol=1,version=Version,build=6,channel="alpha",
            sha256=Core.Hash(availableZip),url=Core.Repository+"/releases/download/v"+Version+"/fixture.zip"};
        int feedChecks=0,downloads=0;
        bool accept=false,corrupt=true;
        string confirmation=null;
        Func<string,Feed> find=work=>{feedChecks++;return feed;};
        Action<Feed,string,Action<long,long?>> download=(selected,path,report)=>{
            downloads++;
            if(corrupt)File.WriteAllText(path,"invalid fixture checksum");
            else File.Copy(availableZip,path);
        };
        Func<IWin32Window,string,bool> ask=(owner,message)=>{confirmation=message;return accept;};
        using(var update=new UpdateWindow(root,false,launcher,find,download,ask)){
            ShowOffscreen(update);
            var check=FindButton(update,"Проверить");
            check.PerformClick();
            WaitFor(()=>check.Enabled,"diagnosis did not complete");
            var repair=FindButton(update,"Восстановить установку");
            Require(repair.Enabled&&WindowStatus(update).Contains("лишние"),"damaged version must offer recovery");
            Require(AllControls(update).OfType<LinkLabel>().Single().Visible,"diagnostic details must be visible");
            Require(repair.Parent.ClientRectangle.Contains(repair.Bounds),"recovery action fits the footer");
            repair.PerformClick();
            Require(confirmation.Contains("сборка 5")&&confirmation.Contains(Path.Combine(root,"repairs"))&&
                downloads==0&&File.Exists(extra)&&!File.Exists(journal),"cancel must preserve installation and report backup location");
            accept=true;
            using(Core.Lock(root,"running.lock")){
                repair.PerformClick();
                Require(repair.Enabled&&downloads==0&&WindowStatus(update).Contains("Менеджер QemuM ещё открыт"),
                    "occupied manager blocks repair before downloading and allows retry");
            }
            repair.PerformClick();
            WaitFor(()=>check.Enabled,"bad package rejection did not complete");
            Require(repair.Enabled&&downloads==1&&!File.Exists(journal)&&File.Exists(extra)&&
                File.ReadAllText(oldLauncher)=="PREVIOUS LOADER"&&WindowStatus(update).Contains("Контрольная сумма"),
                "bad package preserves the old loader and allows retry");
            corrupt=false;
            repair.PerformClick();
            WaitFor(()=>check.Enabled,"repair did not complete");
            FindButton(update,"Запустить менеджер");
            Require(Core.Hash(oldLauncher)==Core.Hash(launcher)&&File.Exists(journal)&&!File.Exists(extra),
                "repair installs a journal-aware loader and a verified package");
            update.Close();
        }
        using(var reopened=new UpdateWindow(root,false,launcher,find,download,ask)){
            ShowOffscreen(reopened);
            var check=FindButton(reopened,"Проверить");
            check.PerformClick();
            WaitFor(()=>check.Enabled,"pending repair was not discovered");
            FindButton(reopened,"Восстановить установку").PerformClick();
            WaitFor(()=>check.Enabled,"resume did not complete");
            Require(feedChecks==1&&downloads==2,"reopening and resuming require no second network check or download");
            FindButton(reopened,"Запустить менеджер").PerformClick();
            WaitFor(()=>File.Exists(Path.Combine(data,"fixture-ready.txt"))&&!File.Exists(journal)||
                File.Exists(Path.Combine(root,"fixture-launch-error.txt")),"manager did not report readiness");
            Require(reopened.IsDisposed&&!File.Exists(Path.Combine(root,"fixture-launch-error.txt"))&&
                File.ReadAllText(sentinel)=="KEEP VM DATA"&&
                Directory.EnumerateFiles(Path.Combine(root,"repairs"),"stand-library-ui.json",SearchOption.AllDirectories).Any(),
                "manager starts from the button and quarantine and data are retained");
        }
        using(var regular=new UpdateWindow(root,false,launcher,find,download,ask)){
            ShowOffscreen(regular);
            var check=FindButton(regular,"Проверить");
            check.PerformClick();
            WaitFor(()=>check.Enabled,"ordinary update check did not complete");
            Require(FindButton(regular,"Переустановить сборку").Enabled&&downloads==2,"healthy installation retains ordinary reinstall");
            regular.Close();
        }
    }
    static System.Collections.Generic.IEnumerable<Control> AllControls(Control root){yield return root;foreach(Control child in root.Controls)foreach(var control in AllControls(child))yield return control;}
    static void Save(Form form,string path){using(var image=new Bitmap(form.Width,form.Height)){form.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));image.Save(path);}}
}

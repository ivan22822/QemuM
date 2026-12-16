using System;
using System.Linq;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using System.Collections.Generic;

static class DashboardTests {
    static int checks;
    static void Check(bool ok,string description){
        if(!ok)throw new Exception(description);
        Console.WriteLine("PASS "+description);checks++;
    }
    static object Snapshot(string ids,string b="1",string stopped=""){
        var machines=J.O();var states=J.O();
        foreach(char ch in ids){
            string id=ch.ToString();
            machines[id]=J.O("id",id,"label",new String('L',180),"epoch",id=="B"?b:"1","state",id=="C"?"paused":"running");
        }
        foreach(char ch in stopped)states[ch.ToString()]="stopped";
        return J.O("machines",machines,"states",states);
    }
    [STAThread] static int Main(string[] args){
        if(args.Length>0){
            try{
                Program.TestMode=true;Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                foreach(var mode in new[]{ThemeMode.Light,ThemeMode.Dark}){
                    Theme.SetMode(mode);
                    using(var main=new MainWindow(args[0],null,true,false))main.CheckDashboard(args[0],mode.ToString());
                }
                return 0;
            }catch(Exception error){File.WriteAllText(Path.Combine(args[0],"error.txt"),error.ToString());return 1;}
        }
        var t=new RunningTabs();
        t.Observe(Snapshot("A"));t.Reveal(new[]{"A"},true);
        t.Observe(Snapshot("BA"));t.Reveal(new[]{"B"},true);
        Check(t.Active=="B","single start");
        t.Observe(Snapshot("EDCBA"));t.Reveal(new[]{"C","D","E"},false);
        Check(String.Join("",t.Order)=="ABCDE"&&t.Active=="B","stand order and selection");
        t.Reveal(new[]{"A","A"},true);Check(t.Active=="A"&&t.Order.Count==5,"deduplication");
        t.Busy.Add("A");t.Active="B";t.Finish("A","1","done");
        Check(!t.Notes.ContainsKey("B")&&t.Notes["A"]=="done","late answer on A");
        t.Observe(Snapshot("ABCDE","2"));t.Finish("B","1","late");
        Check(t.Active=="B"&&!t.Notes.ContainsKey("B")&&t.Order.Count==5,"new epoch");
        t.Hide("B");t.Observe(Snapshot("ABCDE","2"));
        Check(!t.Order.Contains("B")&&t.Active=="C","hidden and adjacent");
        t.Observe(Snapshot("ABDE","2"));Check(t.Unknown.Contains("C")&&t.Active=="C","unknown");
        t.Observe(Snapshot("ABDE","2","C"));Check(t.Active=="D","confirmed stop");
        t.Order.Clear();t.Active=null;t.Observe(Snapshot("ABCDE","2"));t.Reveal(new[]{"C","D","E","A","B"},false);
        Check(t.Active=="C"&&t.Order.Count==5,"restore with paused");
        t.Observe(Snapshot("ABCDEFG","2"));t.Reveal(new[]{"F","X","G"},false);
        Check(t.Order.Count==7&&!t.Order.Contains("X"),"partial group");
        t.Observe(Snapshot("ABCDEFGHIJ","2"));t.Reveal(t.Rows.Keys,false);
        Check(t.Order.Count==10,"ten equal long labels");
        t.Pin();Check(t.Order[0]=="C"&&t.Pinned.Contains("C"),"pin active");
        t.Active="E";t.Pin();t.Move(-1);Check(t.Order[0]=="E","pinned reorder");
        t.Pin();t.Move(-1);Check(t.Order[0]=="C"&&t.Order[1]=="E","pin boundary");
        Check(DashboardView.ValidIp("10.20.30.40")&&new[]{"127.0.0.1","1.2.3","1.2.3.456","01.2.3.4","1.2.3.4 &","224.0.0.1"}.All(x=>!DashboardView.ValidIp(x)),"IPv4 validation");
        Check(DashboardView.ValidLogin("vm-user","65535")&&!DashboardView.ValidLogin("-o","22")&&
            !DashboardView.ValidLogin("root&","22")&&!DashboardView.ValidLogin("user","0")&&!DashboardView.ValidLogin("user","65536"),"SSH validation");
        t.Observe(Snapshot("","2","ABCDEFGHIJ"));Check(t.Active==null&&t.Order.Count==0,"last confirmed stop");
        Console.WriteLine("Dashboard model: "+checks+" checks");
        return 0;
    }
}

sealed partial class MainWindow {
    static IEnumerable<Control> DashboardWalk(Control view){
        foreach(Control c in view.Controls){yield return c;foreach(var n in DashboardWalk(c))yield return n;}
    }
    static void CaptureDashboard(Control view,string folder,string name){
        var form=view as Form;
        if(form!=null&&form.WindowState==FormWindowState.Minimized){
            form.WindowState=FormWindowState.Normal;Application.DoEvents();
        }
        if(form!=null&&form.Width<900)throw new Exception("incomplete capture: "+name);
        using(var image=new Bitmap(view.Width,view.Height)){
            view.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
            image.Save(Path.Combine(folder,name+"-"+view.DeviceDpi+".png"),System.Drawing.Imaging.ImageFormat.Png);
        }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetActiveWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hwnd,System.Text.StringBuilder text,int count);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr hwnd,int message,IntPtr wp,IntPtr lp);
    void CheckPowerCancel(Control view){
        var stop=DashboardWalk(view).OfType<PolarButton>().Single(b=>b.Text=="Принудительно остановить");
        var row=stop.Parent.Controls.OfType<Button>();
        if(!stop.Danger||!row.Any(b=>b.Text=="Выключить"&&b.Top==stop.Top)||DashboardWalk(view).Any(b=>b.Text=="Ещё"))throw new Exception("power actions");
        bool cancelled=false;
        using(var timer=new System.Windows.Forms.Timer{Interval=50}){
            timer.Tick+=(s,e)=>{
                var hwnd=GetActiveWindow();
                var title=new System.Text.StringBuilder(100);
                GetWindowText(hwnd,title,title.Capacity);
                if(title.ToString()!="Подтверждение")return;
                timer.Stop();
                cancelled=PostMessage(hwnd,0x111,new IntPtr(7),IntPtr.Zero); // WM_COMMAND, IDNO
            };
            timer.Start();stop.PerformClick();
        }
        if(!cancelled||!stop.Enabled||Busy)throw new Exception("quit cancelled");
    }
    void CheckLibraryGap(){
        var add=DashboardWalk(this).OfType<Button>().Single(b=>b.Text=="Новая машина");
        var open=add.Parent.Controls.OfType<Button>().Single(b=>b.Text=="Открыть дашборд");
        if(add.Width!=open.Width||add.Height!=open.Height||add.Left!=open.Left||
            open.Top-add.Bottom!=open.Margin.Top||open.Margin.Top<8||open.Bottom>open.Parent.Height)
            throw new Exception("library geometry "+add.Bounds+" "+open.Bounds+" "+open.Parent.Size);
    }
    internal void CheckDashboard(string root,string mode){
        Demo();StartPosition=FormStartPosition.Manual;Location=new Point(-5000,-5000);
        Size=new Size(1024,768);Show();Application.DoEvents();
        CheckLibraryGap();CaptureDashboard(this,root,"manager-"+mode);
        BeginDashboardLaunch("lab-node-9");
        if(dashboard.FindForm()!=this||!dashboard.Visible||managerView.Visible)throw new Exception("inline before launch");
        Manager();
        const string mac="52:54:00:11:22:33";
        var machines=J.O();
        for(int i=0;i<10;i++){
            string id="lab-node-"+i;
            var card=J.O("id","lan","mac",mac,"label","Blue · Access 20","model","virtio-net-pci",
                "prepared",true,"connected",true,"cable",true,"ip","10.38.2.50","ip_source","DHCP","lease","10.38.2.50","saved","A");
            machines[id]=J.O("id",id,"label","Лабораторная машина с одинаковым длинным названием",
                "stand","Лаборатория","state",i==3?"paused":"running","seconds",137,
                "iso","debian-12.iso","activity",J.O("epoch","1","cpu_ms",34000,"io_bytes",73400320,"frames",1204),
                "epoch","1","loaded",true,"cards",new[]{card},"profile","tcg");
        }
        requestedVm="lab-node-9";ApplyDashboard(J.O("machines",machines));
        if(dashboard.Visible||!managerView.Visible)throw new Exception("late QMP reopened dashboard");
        running.Hide("lab-node-9");
        restoreDashboard=true;ApplyDashboard(J.O("machines",machines));
        Application.DoEvents();
        if(dashboard==null||running.Order.Count!=10)throw new Exception("ten tabs");
        var first=dashboard;
        try{
            var buttons=DashboardWalk(first).OfType<Button>().Where(c=>c.AccessibleRole==AccessibleRole.PageTab).ToArray();
            if(buttons.Length!=10)throw new Exception("tab controls");
            buttons.Last().PerformClick();Application.DoEvents();
            if(first!=dashboard||running.Active!="lab-node-9")throw new Exception("tab or window");
            Theme.SetMode(mode=="Dark"?ThemeMode.Light:ThemeMode.Dark);
            Application.DoEvents();
            if(first.BackColor!=Theme.Bg)throw new Exception("live palette");
            Theme.SetMode(mode=="Dark"?ThemeMode.Dark:ThemeMode.Light);
            Application.DoEvents();
            if(first.BackColor!=Theme.Bg||running.Active!="lab-node-9")throw new Exception("theme restore");
            CaptureDashboard(first,root,"long-names-"+mode);
            var names=new[]{"Windows 11 Pro","Debian 12","Ubuntu Server","Fedora Workstation","Alpine Linux",
                            "Windows Server","Rocky Linux","OpenSUSE","Ubuntu Desktop","Debian · Web"};
            for(int i=0;i<names.Length;i++)J.D(machines["lab-node-"+i])["label"]=names[i];
            J.D(machines["lab-node-0"])["profile"]="whpx-windows";
            ApplyDashboard(J.O("machines",machines));Application.DoEvents();
            var updated=DashboardWalk(first).OfType<Button>().Where(c=>c.AccessibleRole==AccessibleRole.PageTab).ToArray();
            updated.First().PerformClick();Application.DoEvents();
            if(!DashboardWalk(first).Any(c=>c.Text.Contains("WHPX-WINDOWS")))throw new Exception("08 profile");
            updated.Last().PerformClick();Application.DoEvents();
            DashboardWalk(first).OfType<Button>().Single(b=>b.Text=="Закрепить").PerformClick();
            Application.DoEvents();
            if(running.Order[0]!="lab-node-9"||!DashboardWalk(first).Any(c=>c.Text=="Копировать IP"&&c.Visible))throw new Exception("pin or IP");
            string copied=null;first.CopyAddress=value=>copied=value;
            DashboardWalk(first).OfType<Button>().Single(b=>b.Text=="Копировать IP").PerformClick();
            if(copied!="10.38.2.50"||!running.Notes[running.Active].Contains(copied))throw new Exception("copy IP and feedback");
            var metric=DashboardWalk(first).Single(c=>c.Text.StartsWith("CPU  "));
            if(!metric.Text.Contains("1204"))throw new Exception("no network counter");
            J.D(machines["lab-node-9"])["epoch"]="2";ApplyDashboard(J.O("machines",machines));
            if(metric.Text.Contains("1204"))throw new Exception("stale epoch");
            J.D(machines["lab-node-9"])["epoch"]="1";ApplyDashboard(J.O("machines",machines));
            Application.DoEvents();
            CheckPowerCancel(first);CaptureDashboard(this,root,"dashboard-"+mode);
            DashboardWalk(first).OfType<Button>().Single(b=>b.Text=="← Менеджер").PerformClick();
            if(!managerView.Visible||running.Order.Count!=10)throw new Exception("back to manager");
            OpenRunning("lab-node-9");
            foreach(float factor in new[]{1.25f,1.2f}){
                Scale(new SizeF(factor,factor));Application.DoEvents();
                string suffix=factor==1.25f?"-scale125":"-scale150";
                CaptureDashboard(this,root,"dashboard-"+mode+suffix);
                Manager();Application.DoEvents();
                CheckLibraryGap();CaptureDashboard(this,root,"manager-"+mode+suffix);
                OpenRunning("lab-node-9");Application.DoEvents();
            }
            first.Shortcut(Keys.Control|Keys.Tab);
            if(running.Active!="lab-node-0")throw new Exception("Ctrl+Tab");
            first.Shortcut(Keys.Control|Keys.Shift|Keys.Tab);
            if(running.Active!="lab-node-9")throw new Exception("Ctrl+Shift+Tab");
            for(int i=0;i<10;i++)first.Shortcut(Keys.Control|Keys.W);
            if(!managerView.Visible||running.Rows.Count!=10)throw new Exception("hide last tab without stop");
            BeginDashboardLaunch("lab-node-0, lab-node-1");
            WatchStand("job",J.O("order",new[]{"lab-node-0","lab-node-1"}));
            ApplyDashboard(J.O("machines",machines,"jobs",J.O("job",J.O("state","completed","steps",
                J.O("lab-node-0","qmp-ready","lab-node-1","already-running")))));
            if(first!=dashboard||!dashboard.Visible||running.Order.Count!=2)throw new Exception("inline group");
            ApplyDashboard(J.O("machines",J.O(),"states",J.O("lab-node-0","stopped","lab-node-1","stopped")));
            if(!managerView.Visible)throw new Exception("last stop");
            var member=J.O("vm","lab-node-9","nic","nic1","mac",mac,"temporary",true,"connected",true);
            string key=new String('a',32);
            var network=J.O("id",key,"name","Blue","members",new object[0]);
            using(var canvas=new StandTopologyCanvas(J.O("members",new[]{"lab-node-9"},"switches",new[]{network}))){
                canvas.Width=900;canvas.ZoomPercent=125;
                canvas.ApplyStatus(J.O("network_diagnostics",new[]{J.O("id",key,"state","connected","members",new[]{member})}));
                if(!canvas.NetworkDetails(0).Contains(mac))throw new Exception("missing temporary NIC");
                CaptureDashboard(canvas,root,"diagram-"+mode);
                canvas.ApplyStatus(null);
                if(canvas.NetworkDetails(0).Contains(mac)||canvas.ZoomPercent!=125)throw new Exception("stale NIC or zoom");
            }
        }finally{Close();}
    }
}

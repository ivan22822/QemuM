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
        using(var image=new Bitmap(view.Width,view.Height)){
            view.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
            image.Save(Path.Combine(folder,name+"-"+view.DeviceDpi+".png"),System.Drawing.Imaging.ImageFormat.Png);
        }
    }
    internal void CheckDashboard(string root,string mode){
        const string mac="52:54:00:11:22:33";
        var machines=J.O();
        for(int i=0;i<10;i++){
            string id="lab-node-"+i;
            var card=J.O("id","lan","mac",mac,"label","Blue · Access 20","model","virtio-net-pci",
                "prepared",true,"connected",true,"cable",true,"lease","10.38.2.50","saved","A");
            machines[id]=J.O("id",id,"label","Лабораторная машина с одинаковым длинным названием",
                "stand","Лаборатория","state",i==3?"paused":"running","seconds",137,
                "epoch","1","loaded",true,"cards",new[]{card},"profile","tcg");
        }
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
            CaptureDashboard(first,root,"dashboard-"+mode);
            foreach(float factor in new[]{1.25f,1.2f}){
                first.Scale(new SizeF(factor,factor));Application.DoEvents();
                CaptureDashboard(first,root,"dashboard-"+mode+(factor==1.25f?"-scale125":"-scale150"));
            }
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
        }finally{first.Close();}
    }
}

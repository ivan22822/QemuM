using System;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

// Offline panel fixture. No program startup, backend, profile, shell or network access.
static class StandPanelTests {
    static void Check(bool ok,string reason){if(!ok)throw new Exception(reason);}
    static void Save(Control c,string path){
        using(var image=new Bitmap(c.Width,c.Height)){
            c.DrawToBitmap(image,c.ClientRectangle);
            image.Save(path+".png",System.Drawing.Imaging.ImageFormat.Png);
        }
    }
    static void Test(ThemeMode mode,float scale,string output){
        Theme.SetMode(mode);
        Check(Theme.IsDark==(mode==ThemeMode.Dark),"palette");
        var stem=Path.Combine(output,mode+"-"+(int)(100*scale));
        var group=J.O("id","lab","name","Сеть B","members",new[]{J.O("vm","Debian","nic","lan")});
        var stand=J.O("members",new[]{"Alpine","Debian"},"order",new[]{"Alpine","Debian"},"switches",new[]{group});
        var grid=new UniformActionGrid{Margin=new Padding(0,0,0,16)};
        foreach(var title in new[]{"Запустить / продолжить","Выключить стенд","Остановить QEMU стенда","Просмотреть план запуска","План выключения"})
            grid.Controls.Add(Theme.Button(title,()=>{},grid.Controls.Count==0,grid.Controls.Count==2));
        CheckBox option;Label notice;ThemedEditor editor;Button ok,cancel;
        var page=StandLaunchLayout.Plan(stand,()=>{},()=>{},out option,out notice,out editor,out ok,out cancel);
        using(var host=StandLaunchLayout.Create(grid,page)){
            host.Size=new Size(990,500);
            host.CreateControl();
            if(scale!=1f)host.Scale(new SizeF(scale,scale));
            foreach(int width in new[]{990,660,460,990}){
                host.Width=(int)(width*scale);
                host.PerformLayout();grid.PerformLayout();page.PerformLayout();
                int gap=page.Top+option.Top-grid.Bottom+grid.Height-grid.Controls.Cast<Control>().Max(b=>b.Bottom);
                File.AppendAllText(stem+".txt",String.Format("width={0} dpi={1} rows={2} gap={3} toggle={4} editor={5}\r\n",host.Width,grid.DeviceDpi,grid.RowCount,gap,option.Height,editor.Height));
                Check(gap>0&&gap<=option.Height,"gap "+gap);
                Check(editor.Top>=option.Bottom&&editor.Height>0&&option.Right<=page.Width,"plan overlap");
                foreach(Control b in grid.Controls)Check(grid.ClientRectangle.Contains(b.Bounds),"clipped button");
            }
            Save(host,stem+"-plan");
        }
        using(var canvas=new StandTopologyCanvas(stand)){
            canvas.Width=940;canvas.CreateControl();
            if(scale!=1f)canvas.Scale(new SizeF(scale,scale));
            string mac="52:54:00:12:06:28";
            var temp=J.O("vm","Alpine","nic","nic120628","temporary",true,"connected",true,"mac",mac);
            var fixedPort=J.O("vm","Debian","nic","lan","connected",true);
            var diag=J.O("id","lab","state","connected","members",new[]{fixedPort,temp});
            var status=J.O("members",J.O("Alpine","running","Debian","running"),"network_diagnostics",new[]{diag});
            canvas.ApplyStatus(status);canvas.ApplyStatus(status);
            string tip=canvas.NetworkDetails(0);
            Check(tip.Contains(mac)&&tip.Contains("до выключения")&&tip.Contains("Debian / lan")&&tip.IndexOf(mac)==tip.LastIndexOf(mac),"missing or duplicate adapter");
            Save(canvas,stem+"-attached");
            diag["members"]=new[]{fixedPort};
            canvas.ApplyStatus(status);
            Check(!canvas.NetworkDetails(0).Contains(mac)&&canvas.NetworkDetails(0).Contains("Debian / lan"),"stale temporary adapter");
            Save(canvas,stem+"-detached");
        }
    }
    [STAThread] static int Main(string[] args){
        try{
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Program.TestMode=true;
            foreach(var mode in new[]{ThemeMode.Light,ThemeMode.Dark})
                foreach(float scale in new[]{1f,1.25f})Test(mode,scale,args[0]);
            return 0;
        }catch(Exception e){File.WriteAllText(Path.Combine(args[0],"error.txt"),e.ToString());return 1;}
    }
}

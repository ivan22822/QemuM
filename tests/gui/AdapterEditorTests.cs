using System;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using System.Reflection;
using System.Runtime.InteropServices;

// Isolated WinForms editor with in-memory stand, no backend or persistence.
static class AdapterEditorTests {
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h,int id,out int value,int size);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr window,IntPtr target,uint flags);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Point pt,uint flags);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor,int kind,out uint dx,out uint dy);
    static void Check(bool ok,string msg){if(!ok)throw new Exception(msg);}
    static void Test(ThemeMode mode,string dir){
        Theme.SetMode(mode);
        var stem=Path.Combine(dir,mode.ToString());
        var group=J.O("id","lab","name","Сеть B","members",new[]{J.O("vm","Debian","nic","lan")});
        var stand=J.O("name","Test","members",new[]{"Alpine","Debian"},"order",new[]{"Alpine","Debian"},"switches",new[]{group});
        Func<string,object> row=name=>J.O("name",name,"data",J.O("network_adapters",new[]{J.O("id","lan","model","virtio-net-pci","mac",name=="Alpine"?"52:54:00:77:00:01":"52:54:00:77:00:02")}));
        using(var form=new StandNetworkEditorWindow(stand,row,(w,data)=>{throw new Exception("save");})){
            var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var t=form.GetType();
            Func<string,object> get=n=>t.GetField(n,flags).GetValue(form);
            int clicks=0;
            form.ManageNic=()=>clicks++;
            form.Show();Application.DoEvents();
            ((WorkspaceTabs)get("tabs")).SelectedIndex=3;
            Application.DoEvents();
            var stack=(Control)get("adapterStack");
            Func<NetworkAdapterReferenceCard[]> cards=()=>stack.Controls.OfType<NetworkAdapterReferenceCard>().ToArray();
            Func<Button> button=()=>(Button)stack.Controls["TemporaryNic"];
            Action<object> update=data=>{
                t.GetField("temporaryNic",flags).SetValue(form,data);
                t.GetMethod("RefreshAdapters",flags).Invoke(form,null);
                Application.DoEvents();
            };
            using(var native=new Form{Text="QemuM · "+mode,ShowInTaskbar=false}){
            Theme.Form(native,760,530);
            native.Show();Application.DoEvents();
            int bg,fg;
            bool set=Theme.Caption(native);
            int a=DwmGetWindowAttribute(native.Handle,35,out bg,4),b=DwmGetWindowAttribute(native.Handle,36,out fg,4);
            bool match=set&&a==0&&b==0&&bg==ColorTranslator.ToWin32(Theme.Bg)&&fg==ColorTranslator.ToWin32(Theme.Text);
            File.WriteAllText(stem+".txt",String.Format("dpi={0} DWM set={1} read={2:X}/{3:X} colors={4:X}/{5:X} readbackMatch={6}\r\n",form.DeviceDpi,set,a,b,bg,fg,match));
            foreach(var screen in Screen.AllScreens){
                uint dx,dy;
                int hr=GetDpiForMonitor(MonitorFromPoint(screen.Bounds.Location,2),0,out dx,out dy);
                File.AppendAllText(stem+".txt","monitor "+screen.Bounds+" dpi="+dx+" hr="+hr+"\r\n");
            }
            using(var bmp=new Bitmap(native.Width,native.Height)){
                bool printed;
                using(var g=Graphics.FromImage(bmp)){
                    IntPtr h=g.GetHdc();
                    try{printed=PrintWindow(native.Handle,h,2);}finally{g.ReleaseHdc(h);}
                }
                if(printed){
                    using(var bar=bmp.Clone(new Rectangle(0,0,bmp.Width,38),bmp.PixelFormat))
                        bar.Save(stem+"-caption.png",System.Drawing.Imaging.ImageFormat.Png);
                    File.AppendAllText(stem+".txt","caption expected="+Theme.Bg+" sampled="+bmp.GetPixel(bmp.Width/2,16)+"\r\n");
                }
            }
            }
            Check(cards().Length==2&&button().Enabled,"initial");
            var baseline=cards().Select(c=>c.Text).ToArray();
            string mac="52:54:00:12:06:28";
            var state=J.O("adapters",new[]{J.O("vm_id","Alpine","network_id","lab","device_id","nic120628","model","virtio-net-pci","mac",mac)});
            button().Focus();Check(button().ContainsFocus,"focus before");
            update(state);update(state);
            Check(button().ContainsFocus,"focus lost");
            button().PerformClick();Check(clicks==1,"action");
            Check(cards().Length==3,"duplicate");
            var temp=cards().Single(c=>c.Text.Contains(mac));
            Check(temp.Text.Contains("До выключения · Сеть B")&&temp.AccessibleName==temp.Text&&((ToolTip)get("linkTips")).GetToolTip(temp)==temp.Text,"tooltip");
            foreach(int width in new[]{1240,990,1240}){
                form.Width=width;Application.DoEvents();
                int last=0;
                foreach(Control c in stack.Controls){
                    Check(c.Top>=last&&c.Right<=stack.Width&&c.Width>0,"bounds "+c.Bounds+" "+stack.Size+" "+c.GetType());
                    last=c.Bottom;
                }
                File.AppendAllText(stem+".txt","width="+form.Width+" stack="+stack.Size+" card="+temp.Bounds+"\r\n");
            }
            Action<string> save=s=>{
                using(var bitmap=new Bitmap(stack.Width,stack.Height)){
                    stack.DrawToBitmap(bitmap,stack.ClientRectangle);
                    bitmap.Save(stem+s+".png",System.Drawing.Imaging.ImageFormat.Png);
                }
            };
            save("-attached");
            update(J.O("operation_id","pending"));
            Check(stack.Controls.OfType<Label>().Any(l=>l.Text.Contains("Операция не завершена")),"pending");
            update(null);
            Check(temp.IsDisposed&&cards().Select(c=>c.Text).SequenceEqual(baseline)&&!(bool)get("dirty"),"cleanup");
            Check(!stack.Controls.OfType<Label>().Any(l=>l.Text.Contains("Операция не завершена")),"stale warning");
            save("-detached");
        }
    }
    [STAThread] static int Main(string[] args){
        try{
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Program.TestMode=true;
            foreach(var mode in new[]{ThemeMode.Light,ThemeMode.Dark})Test(mode,args[0]);
            return 0;
        }catch(Exception e){File.WriteAllText(Path.Combine(args[0],"error.txt"),e.ToString());return 1;}
    }
}
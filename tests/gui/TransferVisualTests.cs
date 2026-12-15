using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
using System.Reflection;
using System.Threading.Tasks;
using System.Collections.Generic;

static class TransferVisualTests {
    static T Field<T>(object instance,string key){
        return (T)instance.GetType().GetField(key,BindingFlags.Instance|BindingFlags.NonPublic).GetValue(instance);
    }
    static void Check(bool valid,string reason){if(!valid)throw new Exception(reason);}
    static IEnumerable<Control> Tree(Control root){
        yield return root;
        foreach(Control item in root.Controls)foreach(Control child in Tree(item))yield return child;
    }
    static void CheckDeletion(string root,string plans){
        using(var main=new MainWindow(root,null,true,false)){
            foreach(var name in new[]{"qcow2","raw","vbox"})foreach(var mode in new[]{"keep","remove"}){
                string file=Path.Combine(plans,name+"-"+mode+".json");
                var plan=J.Json().DeserializeObject(File.ReadAllText(file));
                using(var dialog=new DeleteDialog(main,plan)){
                    dialog.Show();Application.DoEvents();
                    string text=Field<ThemedEditor>(dialog,"files").Text;
                    foreach(var disk in new[]{"disk-0.qcow2","disk-1.qcow2"})
                        Check(text.Contains(disk),name+" missing "+disk);
                    Check(!Field<Button>(dialog,"delete").Enabled,"unconfirmed delete");
                }
            }
        }
    }
    static void Capture(string output,int percent,ThemeMode mode,bool move){
        bool finish=false;
        Func<string,object,Task<object>> rpc=(cmd,request)=>Task.FromResult<object>(
            finish?J.O("done",true,"error","test complete"):cmd.EndsWith("_status")?J.O("phase","Копирование диска","completed",805306368L,"total",2147483648L,"can_cancel",true):
            J.O("detail","lab-copy   ·   2 CPU   ·   2048 МБ\r\n"+(move?"AHCI   ·   BIOS   ·   NAT с новым MAC":"ZIP   ·   версия 1   ·   CRC + SHA-256")+
            "\r\nДиск 1   ·   16 ГБ\r\nДиск 2   ·   8 ГБ\r\nСвободно 128 ГБ. Исходные диски сохраняются.",
            "disk_count",2,"controller",move?"AHCI":"VirtIO","required_bytes",34359738368L,
            "free_bytes",137438953472L,"operation_id","demo","conflicts",new object[0]));
        using(var form=move?(Form)new VBoxMoveDialog(rpc,null):new ZipRestoreDialog(rpc,null)){
            form.Show();Application.DoEvents();
            float k=percent/100f;
            if(percent!=100)form.Scale(new SizeF(k,k));
            form.Height=(int)((move?1230:975)*k);
            Field<FieldInput>(form,"machine").Text="lab-copy";
            Field<FieldInput>(form,"source").Text=move?@"C:\Lab\Linux.vbox":@"C:\Lab\Linux.zip";
            Field<FieldInput>(form,"target").Text=@"D:\Machines\lab-copy";
            if(move){
                Field<ThemedSelector>(form,"network").SelectedIndex=1;
                Field<CheckBox>(form,"offline").Checked=true;
                Field<CheckBox>(form,"driver").Checked=true;
                ((VBoxMoveDialog)form).Preview().GetAwaiter().GetResult();
            }else ((ZipRestoreDialog)form).Preview().GetAwaiter().GetResult();
            var feedback=Field<TransferFeedback>(form,"feedback");
            var job=move?((VBoxMoveDialog)form).Restore():((ZipRestoreDialog)form).Restore();
            Check(!job.IsCompleted,"expected active transfer");
            form.PerformLayout();Application.DoEvents();
            var view=Field<ScrollSurface>(form,"view");
            view.ScrollOffset=0;
            for(int i=0;i<4&&view.ScrollBar.Maximum>0;i++){
                form.Height+=view.ScrollBar.Maximum+10;Application.DoEvents();
            }
            Check(feedback.Summary.Visible&&feedback.Summary.AccessibleName.Contains("32 ГБ"),"preview card");
            Check(feedback.Bar.Value==37&&feedback.Status.Text.Contains("37%"),"percentage");

            foreach(var check in Tree(form).OfType<CheckBox>()){
                Check(check.ForeColor==Theme.Text&&check.BackColor==Theme.Bg,"checkbox colors");
                Check(check.Enabled&&!check.AutoCheck&&!check.TabStop,"readable locked checkbox");
                Check(check.Visible&&check.Right<=check.Parent.ClientSize.Width,"clipped checkbox");
            }
            foreach(var button in Tree(form).OfType<Button>().Where(b=>b.Visible))
                Check(button.Right<=button.Parent.ClientSize.Width,"clipped button "+button.Text);
            foreach(int pos in new[]{0,view.ScrollBar.Maximum>400?view.ScrollBar.Maximum/2:0,view.ScrollBar.Maximum}.Distinct()){
            view.ScrollOffset=pos;Application.DoEvents();
            if(pos==view.ScrollBar.Maximum){
                var bounds=view.RectangleToClient(feedback.Bar.RectangleToScreen(feedback.Bar.ClientRectangle));
                Check(bounds.Top>=0&&bounds.Bottom<=view.ClientSize.Height-view.Padding.Bottom,"progress outside viewport "+bounds);
            }
            using(var bitmap=new Bitmap(form.Width,form.Height)){
                form.DrawToBitmap(bitmap,new Rectangle(Point.Empty,bitmap.Size));
                bitmap.Save(Path.Combine(output,form.GetType().Name+"-"+mode+"-"+percent+(pos==0?"":pos==view.ScrollBar.Maximum?"-bottom":"-middle")+".png"),System.Drawing.Imaging.ImageFormat.Png);
            }}
            finish=true;
            while(!job.IsCompleted){Application.DoEvents();System.Threading.Thread.Sleep(10);}
            job.GetAwaiter().GetResult();
        }
    }
    [STAThread] static int Main(string[] args){
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Program.TestMode=true;
        Directory.CreateDirectory(args[0]);
        try{
            CheckDeletion(args[1],args[2]);
            foreach(var mode in new[]{ThemeMode.Light,ThemeMode.Dark}){
                Theme.SetMode(mode);
                foreach(var pct in new[]{100,125,150})foreach(bool move in new[]{false,true})Capture(args[0],pct,mode,move);
            }
            File.WriteAllText(Path.Combine(args[0],"verified.txt"),"DeleteDialog and layout checks passed");
            return 0;
        }catch(Exception error){File.WriteAllText(Path.Combine(args[0],"error.txt"),error.ToString());return 1;}
    }
}

using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;

static class HotNetworkDialogTests {
    [STAThread] static int Main(string[] args){
        try{
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Program.TestMode=true;
            object state;
            if(args.Length==4){
                using(var backend=new Backend(args[1],args[2])){
                    backend.Open();
                    state=backend.Call("stand_hot_network",J.Json().DeserializeObject(File.ReadAllText(args[3])));
                    if(!J.B(state,"connected"))throw new Exception("Recovered relay disconnected");
                    File.WriteAllText(args[0]+".json",J.Json().Serialize(state));
                }
            }else{
                var end=J.O("vm","Alpine Lab","nic","lan","name","Сегмент A");
                state=args.Length==1?J.O("candidates",new[]{end}):
                    J.O("endpoint",end,"mac","52:54:00:77:00:01","choice","b","connected",true,
                        "targets",new[]{J.O("id","a","name","Сегмент A"),J.O("id","b","name","Сегмент B")});
            }
            bool preview=args.Length==3&&args[1]=="--preview";
            if(preview){
                state=J.Json().DeserializeObject(File.ReadAllText(args[2]));
                var data=J.D(state);
                data["choice"]="nat";data["connected"]=true;
                data["targets"]=new[]{J.O("id","nat","name","Изолированный NAT"),J.O("id","external","name","Внешний NAT")};
            }
            ThemedSelector selector;
            using(var form=MainWindow.HotNetworkDialog(state,out selector)){
                form.StartPosition=FormStartPosition.Manual;
                form.Location=new Point(-4000,-4000);
                form.Show();Application.DoEvents();
                if(selector.SelectedIndex<0||!selector.Visible||!selector.Parent.ClientRectangle.Contains(selector.Bounds))
                    throw new Exception("Selector outside the dialog");
                var targets=J.A(J.V(state,"targets"));
                if(targets.Length>0&&J.S(targets[selector.SelectedIndex],"id")!=J.S(state,"choice"))
                    throw new Exception("Stale selected route");
                if(preview){
                    var warning=form.Controls.Find("ForwardNotice",true)[0];
                    if(warning.Visible)throw new Exception("Stale warning");
                    selector.SelectedIndex=1;Application.DoEvents();
                    if(!warning.Visible||!warning.Text.Contains("TCP ")||!warning.Text.Contains("UDP ")||
                        !warning.Text.Contains("пропущены: 1.")||warning.Right>warning.Parent.ClientSize.Width)
                        throw new Exception("Missing or clipped forwarding warning");
                }
                using(var image=new Bitmap(form.Width,form.Height)){
                    form.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
                    image.Save(args[0],System.Drawing.Imaging.ImageFormat.Png);
                }
                form.Close();
            }
            return 0;
        }catch(Exception error){File.WriteAllText(args[0]+".error",error.ToString());return 1;}
    }
}

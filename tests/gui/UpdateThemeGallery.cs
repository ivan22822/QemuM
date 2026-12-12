using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;

// Compile with compile_launcher and Launcher.cs. No feeds, package inspection,
// installation or launch. Fixtures exist only inside this temporary root.
static class UpdateThemeGallery {
    [STAThread] static int Main(string[] args){
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var output=Directory.CreateDirectory(args[0]).FullName;
        var root=Path.Combine(Path.GetTempPath(),"QemuM-update-ui-"+Guid.NewGuid().ToString("N"));
        var data=Directory.CreateDirectory(Path.Combine(root,"data")).FullName;
        try {
            foreach(var mode in new[]{"Light","Dark"}){
                File.WriteAllText(Path.Combine(data,"qemum-theme.txt"),mode);
                string suffix="-"+mode.ToLowerInvariant()+".png";
                using(var window=new UpdateWindow(root,false)){
                    Show(window,mode);
                    foreach(var action in window.Controls.OfType<FlowLayoutPanel>().SelectMany(f=>f.Controls.OfType<Button>()))
                        if(!action.Parent.ClientRectangle.Contains(action.Bounds))throw new Exception("Footer clips "+action.Text);
                    Save(window,Path.Combine(output,"update"+suffix));
                    var progress=window.Controls.OfType<Panel>().SelectMany(p=>p.Controls.OfType<Panel>())
                        .SelectMany(p=>p.Controls.OfType<ComponentProgress>()).Single();
                    progress.Parent.Visible=true;
                    progress.Report("Загрузка",64*1048576,100*1048576);
                    Application.DoEvents();
                    Save(window,Path.Combine(output,"update-progress"+suffix));
                    window.Close();
                }
                using(var recovery=new RecoveryDetails("Не удалось проверить файлы приложения.",
                    "Демонстрационные данные. Параметры виртуальных машин сохранены.",root)){
                    Show(recovery,mode);
                    Save(recovery,Path.Combine(output,"recovery"+suffix));
                    recovery.Close();
                }
            }
            return 0;
        }catch(Exception error){
            File.WriteAllText(Path.Combine(output,"update-theme-error.txt"),error.ToString());
            return 1;
        }finally{Directory.Delete(root,true);}
    }
    static void Show(Form window,string mode){
        window.StartPosition=FormStartPosition.Manual;
        window.Location=new Point(-4000,-4000);
        window.Show();
        Application.DoEvents();
        if(window.BackColor!=Theme.Bg||(!Theme.HighContrast&&Theme.IsDark!=(mode=="Dark")))
            throw new Exception("Unexpected "+mode+" appearance.");
    }
    static void Save(Form window,string path){
        using(var image=new Bitmap(window.Width,window.Height)){
            window.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
            var area=new Rectangle(window.PointToScreen(Point.Empty)-new Size(window.Location),window.ClientSize);
            using(var client=image.Clone(area,PixelFormat.Format24bppRgb))client.Save(path,ImageFormat.Png);
        }
    }
}

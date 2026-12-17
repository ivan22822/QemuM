using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
using System.Collections.Generic;

static class StandNicDialogTests {
    static IEnumerable<Control> Walk(Control root){
        foreach(Control item in root.Controls){
            yield return item;
            foreach(var child in Walk(item))yield return child;
        }
    }
    [STAThread] static int Main(string[] args){
        try{
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Program.TestMode=true;
            string name="Alpine · лабораторный стенд для проверки сетевой связности";
            string network="Изолированная сеть B";
            foreach(var theme in new[]{ThemeMode.Light,ThemeMode.Dark}){
                Theme.SetMode(theme);
                foreach(float scale in new[]{1F,1.25F})
                foreach(bool narrow in new[]{false,true})
                foreach(string mode in new[]{"prepare","add","remove","recover","blocked"}){
                    var data=J.O("action",mode,"vm",name,"network",network,"mac","52:54:00:11:22:33","slot","rp1",
                        "warning","Соединение прервётся. Проверь другой канал управления. Аренда DHCP может сохраняться до истечения срока.",
                        "reason","Выключи стенд и подготовь слот до запуска.",
                        "candidates",new[]{J.O("vm",name,"network",network,"choice",J.O("vm",name))});
                    using(var form=new StandNicDialog(data)){
                        if(form.AutoScaleMode!=AutoScaleMode.Dpi)throw new Exception("AutoScaleMode.Dpi required");
                        if(Walk(form).OfType<FlowLayoutPanel>().Any(p=>p.AutoScroll))throw new Exception("unthemed AutoScroll flow");
                        if(!Walk(form).OfType<ScrollSurface>().Any())throw new Exception("missing ScrollSurface");
                        form.StartPosition=FormStartPosition.Manual;
                        form.Location=new Point(-4000,-4000);
                        if(scale>1F)form.Scale(new SizeF(scale,scale));
                        if(narrow)form.Size=form.MinimumSize;
                        form.Show();Application.DoEvents();
                        if(scale==1F&&mode=="prepare"&&!narrow)
                            File.WriteAllText(Path.Combine(args[0],"dpi.txt"),form.DeviceDpi.ToString());
                        var buttons=Walk(form).OfType<Button>().Where(b=>b.Visible&&b.Text.Length>0).ToArray();
                        var submit=buttons.FirstOrDefault(b=>b.Text!="Закрыть"&&b.Text!="×");
                        if(mode=="prepare"&&form.Choice==null)throw new Exception("missing selection");
                        foreach(var b in buttons)if(!b.Parent.ClientRectangle.Contains(b.Bounds))throw new Exception("clipped: "+mode+" "+b.Text+" scale="+scale+" narrow="+narrow);
                        foreach(var sel in Walk(form).OfType<ThemedSelector>().Where(s=>s.Visible))
                            if(sel.Width<=0||sel.Right>sel.Parent.ClientSize.Width)throw new Exception("selector clipped: "+sel.Bounds+" in "+sel.Parent.ClientSize);
                        foreach(var lbl in Walk(form).OfType<Label>().Where(l=>l.Visible&&l.Parent is FlowLayoutPanel))
                            if(lbl.Right>lbl.Parent.ClientSize.Width+1)throw new Exception("label overflow: "+mode+" "+lbl.Bounds+" in "+lbl.Parent.ClientSize);
                        if(theme==ThemeMode.Dark&&scale==1.25F&&!narrow)
                            using(var image=new Bitmap(form.Width,form.Height)){
                                form.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
                                image.Save(Path.Combine(args[0],mode+"-dark-125.png"),System.Drawing.Imaging.ImageFormat.Png);
                            }
                        if(theme==ThemeMode.Light&&scale==1F&&!narrow)
                            using(var image=new Bitmap(form.Width,form.Height)){
                                form.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
                                image.Save(Path.Combine(args[0],mode+".png"),System.Drawing.Imaging.ImageFormat.Png);
                            }
                        if(mode=="add"||mode=="remove"||mode=="recover"){
                            int count=0;form.Submit=()=>count++;
                            submit.PerformClick();submit.PerformClick();
                            if(count!=1)throw new Exception("duplicate or missing click: "+mode);
                            form.Complete("Результат операции",true);
                            if(submit.Visible)throw new Exception("action still visible");
                        }
                        form.Close();
                    }
                }
            }
            Theme.SetMode(ThemeMode.Light);
            return 0;
        }catch(Exception e){File.WriteAllText(Path.Combine(args[0],"error.txt"),e.ToString());return 1;}
    }
}

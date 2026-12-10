using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

static class VlanEditorTests {
    static IEnumerable<Control> All(Control root){
        yield return root;
        foreach(Control child in root.Controls)
            foreach(var item in All(child))yield return item;
    }
    static void Check(bool result,string detail){if(!result)throw new Exception(detail);}
    static Button Button(Form form,string text){return All(form).OfType<Button>().Single(item=>item.Text==text);}
    static T Field<T>(object value,string name){return (T)value.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic).GetValue(value);}

    static void Dialog(StandNetworkEditorWindow owner,Button button,Action<Form> act){
        Exception failure=null;
        using(var timer=new Timer{Interval=20}){
            timer.Tick+=(sender,args)=>{
                var modal=Application.OpenForms.Cast<Form>().FirstOrDefault(form=>form.Owner==owner&&form.Visible);
                if(modal==null)return;
                timer.Stop();
                try{act(modal);}catch(Exception error){failure=error;modal.Close();}
            };
            timer.Start();button.PerformClick();timer.Stop();
        }
        if(failure!=null)throw failure;
    }

    [STAThread]static int Main(){
        try{
            Application.EnableVisualStyles();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Program.TestMode=true;
            var members=new[]{J.O("vm","a","nic","lan"),J.O("vm","b","nic","lan")};
            var row=J.O("schema_version",4,"id",new string('a',32),"revision",1,"name","VLAN fixture","description","",
                "members",new[]{"a","b"},"order",new[]{"a","b"},"startup",J.O("a",J.O("delay",0,"ready","qmp","timeout",60),
                    "b",J.O("delay",0,"ready","qmp","timeout",60)),"links",new object[0],"multicast",new object[0],
                "switches",new[]{J.O("id",new string('b',32),"name","Switch","members",members)});
            string original=J.Json().Serialize(row);
            using(var owner=new Form())
            using(var editor=new StandNetworkEditorWindow(row,name=>J.O("data",J.O("network_adapters",
                new[]{J.O("id","lan","model","virtio-net-pci","mac",name=="a"?"52:54:00:00:00:01":"52:54:00:00:00:02")})),(window,draft)=>{})){
                owner.Show();editor.Show(owner);Application.DoEvents();
                Field<WorkspaceTabs>(editor,"tabs").SelectedIndex=1;Application.DoEvents();
                Field<ThemedList>(editor,"switchList").SelectedIndex=0;
                var segments=Button(editor,"Сегменты VLAN…");
                Check(segments.CanSelect,"segments button is keyboard selectable");
                Dialog(editor,segments,modal=>{
                    Button(modal,"+ Сегмент").PerformClick();
                    Check(All(modal).OfType<NumberInput>().Count()==2,"second VLAN editor row");
                    var key=Message.Create(modal.Handle,0x100,new IntPtr((int)Keys.Escape),new IntPtr(1));
                    Check(modal.PreProcessMessage(ref key),"Escape cancels modal edits");
                });
                Check(J.N(editor.Result(),"schema_version")==4,"cancel kept transparent schema");
                Dialog(editor,segments,modal=>{
                    Button(modal,"+ Сегмент").PerformClick();
                    var names=All(modal).OfType<FieldInput>().Where(c=>c.AccessibleName=="Название сегмента").ToArray();
                    names[0].Text="Office";names[1].Text="Lab";
                    Button(modal,"Применить к черновику").PerformClick();
                });
                var port=All(editor).OfType<Button>().First(item=>item.Text.StartsWith("VLAN · Access"));
                Dialog(editor,port,modal=>{
                    All(modal).OfType<ThemedSelector>().Single(c=>c.AccessibleName=="Режим порта").SelectedIndex=1;
                    foreach(var check in All(modal).OfType<CheckBox>())check.Checked=true;
                    Button(modal,"Применить к черновику").PerformClick();
                });
                var result=editor.Result();
                var group=J.A(J.V(result,"switches")).Single();
                Check(J.N(result,"schema_version")==5,"managed draft schema");
                Check(J.A(J.V(group,"segments")).Length==2,"two configured VLANs");
                var end=J.A(J.V(group,"members")).First();
                Check(StandNetworkEditorWindow.VlanPortText(group,end).Contains("Trunk Office [1], Lab [2]"),"topology label includes mode, segment names, and tags");
                Check(J.Json().Serialize(row)==original,"original stand remains untouched");
                foreach(var size in new[]{new Size(990,650),new Size(1240,820)}){
                    editor.Size=size;Application.DoEvents();
                    var button=Button(editor,"Сегменты VLAN…");
                    Check(button.Visible&&button.Width>0,"VLAN controls near default and minimum window sizes");
                }
                editor.Scale(new SizeF(1.5F,1.5F));Application.DoEvents();
                Dialog(editor,Button(editor,"Сегменты VLAN…"),modal=>{
                    modal.Scale(new SizeF(1.5F,1.5F));Application.DoEvents();
                    var apply=Button(modal,"Применить к черновику");
                    Check(apply.Visible&&apply.CanSelect,"apply button available at simulated 150% scaling");
                    Check(modal.ClientRectangle.Contains(modal.RectangleToClient(apply.RectangleToScreen(apply.ClientRectangle))),
                        "apply button fits the dialog at simulated 150% scaling");
                    modal.Close();
                });
                object request=null;
                using(var live=new StandNetworkEditorWindow(result,name=>J.O("data",J.O("network_adapters",
                    new[]{J.O("id","lan","model","virtio-net-pci","mac",name=="a"?"52:54:00:00:00:01":"52:54:00:00:00:02")})),
                    (window,draft)=>{},liveMove:value=>{request=value;return result;})){
                    live.Show(owner);Application.DoEvents();
                    Field<WorkspaceTabs>(live,"tabs").SelectedIndex=1;Application.DoEvents();
                    Field<ThemedList>(live,"switchList").SelectedIndex=0;
                    Dialog(live,Button(live,"Горячая смена VLAN…"),modal=>Button(modal,"Переключить").PerformClick());
                    var wait=System.Diagnostics.Stopwatch.StartNew();
                    while(live.LiveResult==null&&wait.ElapsedMilliseconds<2000){Application.DoEvents();System.Threading.Thread.Sleep(10);}
                    Check(live.LiveResult!=null&&J.S(request,"vm")=="b"&&J.S(request,"nic")=="lan","hot move uses only the saved Access port");
                    var target=J.A(J.V(group,"segments"))[1];
                    Check(J.S(request,"target")==J.S(target,"id")&&J.N(request,"revision")==1,"hot move passes the target and stand revision");
                }
            }
            Console.WriteLine("VLAN editor: draft, keyboard, simulated scaling and hot Access confirmation passed");
            return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
}

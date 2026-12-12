using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

static class StandIpv4Tests {
    static T Field<T>(object target,string name){
        return (T)target.GetType().GetField(name,BindingFlags.NonPublic|BindingFlags.Instance).GetValue(target);
    }
    static void Check(bool success,string label){if(!success)throw new Exception(label);}
    static IEnumerable<Control> Children(Control parent){
        return parent.Controls.Cast<Control>().SelectMany(child=>new[]{child}.Concat(Children(child)));
    }
    static void RunDialog(StandNetworkEditorWindow editor,Action<StandIpv4Dialog> edit){
        Exception problem=null;
        editor.BeginInvoke((Action)(()=>{
            var dialog=Application.OpenForms.OfType<StandIpv4Dialog>().Single();
            try{edit(dialog);}
            catch(Exception failure){problem=failure;dialog.CloseImmediately();}
        }));
        Field<Button>(editor,"ipv4Edit").PerformClick();
        if(problem!=null)throw new Exception("DHCPv4 dialog",problem);
    }
    static object Row(string vm){
        return J.O("data",J.O("network_adapters",new[]{J.O("id","lan","mac","52:54:00:00:00:"+(vm=="a"?"01":"02"))}));
    }
    static object Fixture(bool vlan){
        string id=new string('a',32),other=new string('b',32);
        var members=new[]{J.O("vm","a","nic","lan"),J.O("vm","b","nic","lan")};
        var group=J.O("id",new string('c',32),"name","LAN","members",members);
        if(vlan){
            group["segments"]=new[]{J.O("id",id,"name","Первый","vlan",10),J.O("id",other,"name","Второй","vlan",20)};
            foreach(var end in members){end["mode"]="access";end["segments"]=new[]{id};}
        }
        return J.O("id",new string('d',32),"name","Test","description","","revision",1,"schema_version",vlan?5:4,
            "members",new[]{"a","b"},"order",new[]{"a","b"},"switches",new[]{group},
            "links",new object[0],"multicast",new object[0]);
    }
    static object Scope(object stand,bool vlan){
        var group=J.A(J.V(stand,"switches"))[0];
        return J.V(vlan?J.A(J.V(group,"segments"))[1]:group,"ipv4");
    }
    static void Exercise(bool managed,string output){
        var original=Fixture(managed);
        using(var editor=new StandNetworkEditorWindow(original,Row,(window,draft)=>{})){
            editor.Show();Application.DoEvents();
            Field<WorkspaceTabs>(editor,"tabs").SelectedIndex=1;
            Field<ThemedList>(editor,"switchList").SelectedIndex=0;
            if(managed)Field<ThemedSelector>(editor,"ipv4Area").SelectedIndex=1;
            RunDialog(editor,dialog=>{
                Check(Field<ThemedSelector>(dialog,"mode").SelectedIndex==0,"legacy manual mode");
                Field<ThemedSelector>(dialog,"mode").SelectedIndex=1;
                dialog.CloseImmediately();
            });
            Check(Scope(editor.Result(),managed)==null,"cancel kept old configuration");
            RunDialog(editor,dialog=>{
                Field<ThemedSelector>(dialog,"mode").SelectedIndex=managed?2:1;
                Field<FieldInput>(dialog,"subnet").Text="10.38.1.0/24";
                Field<FieldInput>(dialog,"server").Text="10.38.1.1";
                Field<FieldInput>(dialog,"first").Text="10.38.1.20";
                Field<FieldInput>(dialog,"last").Text="10.38.1.10";
                var apply=Children(dialog).OfType<Button>().Single(button=>button.Text=="Применить к черновику");
                apply.PerformClick();
                Check(dialog.Visible&&Field<Label>(dialog,"error").Text.Contains("Первый адрес"),"invalid pool is shown inline");
                Field<FieldInput>(dialog,"last").Text="10.38.1.40";
                if(managed)Field<ThemedEditor>(dialog,"reservations").Text="52:54:00:00:00:01 10.38.1.19";
                apply.PerformClick();
            });
            var result=editor.Result();
            Check(J.N(result,"schema_version")==6,"upgraded stand schema");
            Check(J.S(Scope(result,managed),"mode")== (managed?"dhcp-reserved":"dhcp"),"saved expected scope");
            Check(Scope(original,managed)==null,"original definition remains unchanged");
            if(managed){
                var group=J.A(J.V(result,"switches"))[0];
                Check(J.V(J.A(J.V(group,"segments"))[0],"ipv4")==null,"other VLAN unchanged");
            }
            File.WriteAllText(Path.Combine(output,managed?"managed.json":"flat.json"),J.Json().Serialize(result));
            RunDialog(editor,dialog=>{
                Check(Field<FieldInput>(dialog,"subnet").Text=="10.38.1.0/24","scope reopened");
                Field<ThemedSelector>(dialog,"mode").SelectedIndex=0;
                Children(dialog).OfType<Button>().Single(button=>button.Text=="Применить к черновику").PerformClick();
            });
            Check(Scope(editor.Result(),managed)==null,"manual removes DHCP scope");
            editor.CloseImmediately();
        }
    }
    [STAThread] static int Main(string[] args){
        try{
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Program.TestMode=true;
            Exercise(false,args[0]);Exercise(true,args[0]);
            var diagnostic=StandNetworksWindow.Describe(J.O("dhcp",new[]{J.O("vlan",20,"name","Второй","active",true,"leased",3,"offered",1,"declined",0)}));
            Check(diagnostic.Contains("VLAN 20")&&diagnostic.Contains("аренд 3"),"lease counts displayed");
            Console.WriteLine("PASS flat and VLAN editors, cancellation, validation, schema migration and lease diagnostics");
            return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
}

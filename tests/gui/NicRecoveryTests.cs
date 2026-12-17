using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Threading.Tasks;

sealed partial class MainWindow {
    static IEnumerable<Control> NicControls(Control parent){
        foreach(Control child in parent.Controls){
            yield return child;
            foreach(var next in NicControls(child))yield return next;
        }
    }
    async Task WaitNic(Func<bool> ready,string stage){
        var until=DateTime.UtcNow.AddSeconds(20);
        while(!ready()){
            if(TestError!=null)throw TestError;
            if(DateTime.UtcNow>until)throw new Exception(stage+" / "+footer.Text+" / "+nicCaption+" / "+nicSnapshot+" / "+J.S(selectedStand,"id")+" / "+String.Join(",",standMemberStatusLabels.Values.Select(x=>x.Text)));
            await Task.Delay(50);
        }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    internal async Task CheckFiveMachines(string first,string focus=null){
        await WaitNic(()=>!Busy&&running.Rows.Count==5,"five real QEMU processes");
        SelectVm(first);
        StartLibrarySelection();
        await WaitNic(()=>running.Active==first&&inDashboard,"first active");
        var other=running.Rows.Keys.First(n=>n!=first);
        SelectVm(other);
        StartVm(other,quick:true);
        await WaitNic(()=>running.Active==other&&running.Order.Count==2,"repeat start opens tab");
        OpenRunning(null);
        await WaitNic(()=>inDashboard&&running.Order.Count==5,"restore five");
        var panel=dashboard;
        OpenRunning(first);OpenRunning(first);
        if(running.Active!=first||running.Order.Count!=5||panel!=dashboard||
           running.Rows.Values.Count(r=>J.S(r,"state")=="paused")!=1)
            throw new Exception("wrong active tab or paused guest");
        dashboard.Shortcut(Keys.Control|Keys.W);
        if(running.Order.Count!=4||running.Rows.Count!=5)throw new Exception("hide");
        Manager();OpenRunning(null);
        await WaitNic(()=>running.Order.Count==5&&dashboard==panel,"restore hidden");
        if(focus!=null){
            OpenRunning(focus);
            await WaitNic(()=>running.Active==focus&&J.B(running.Rows[focus],"loaded"),"stand member");
            var row=running.Rows[focus];
            var epoch=J.S(row,"epoch");
            await Backend.CallAsync("control",J.O("name",focus,"confirm",focus,"action","reset","vm_epoch",epoch));
            Poll();
            await Task.Delay(1500);
            if(!running.Current(focus,epoch)||running.Active!=focus||running.Order.Count!=5)
                throw new Exception("reset changed tab");
            using(var target=System.Diagnostics.Process.GetProcessById(J.N(row,"pid"))){
                var hwnd=target.MainWindowHandle;
                if(hwnd==IntPtr.Zero)throw new Exception("No SDL window");
                NicControls(dashboard).OfType<Button>().Single(b=>b.Text=="Открыть консоль").PerformClick();
                await WaitNic(()=>GetForegroundWindow()==hwnd,"selected QEMU foreground");
                File.AppendAllText(Path.Combine(RootPath,"focus.log"),"PASS foreground and reset, DPI "+DeviceDpi+Environment.NewLine);
            }
        }
    }
    internal async Task CheckPendingDashboard(string id,string vm,string op){
        await WaitNic(()=>!Busy&&running.Rows.ContainsKey(vm),"find VM with pending adapter");
        OpenRunning(vm);
        await WaitNic(()=>running.Active==vm&&J.S(running.Rows[vm],"pending")==op,"pending operation on original VM");
        if(J.S(running.Rows[vm],"stand_id")!=id||
           !NicControls(dashboard).OfType<Button>().Any(b=>b.Visible&&b.Text=="Сверить незавершённую операцию")||
           !NicControls(dashboard).Any(c=>c.Visible&&c.Text.Contains("rp1")&&c.Text.Contains("не подтверждён")))
            throw new Exception("No reconciliation at original adapter");
        var other=running.Rows.Keys.First(n=>n!=vm);
        OpenRunning(other);
        await WaitNic(()=>J.S(running.Rows[other],"slot_blocked")==vm,"pending owner on neighbor");
        if(NicControls(dashboard).OfType<Button>().Any(b=>b.Visible&&b.Text=="Сверить незавершённую операцию"))
            throw new Exception("Unrelated machine can trigger reconciliation");
        NicControls(dashboard).OfType<Button>().Single(b=>b.Visible&&b.Text=="Перейти к сверке").PerformClick();
        await WaitNic(()=>running.Active==vm&&J.S(running.Rows[vm],"pending")==op,"pending on return");
        var result=await Backend.CallAsync("stand_nic_recover",J.O("id",id,"operation_id",op,"confirm",op));
        File.WriteAllText(Path.Combine(RootPath,"recovered.json"),J.Json().Serialize(result));
        await WaitNic(()=>J.B(running.Rows[vm],"loaded")&&J.S(running.Rows[vm],"pending")=="","recovery reflected");
        Manager();
    }
    internal async Task CheckLiveDashboard(string id,string vm,string expected){
        await WaitNic(()=>!Busy&&running.Rows.Count==4,"dashboard discovery");
        OpenRunning(null);
        await WaitNic(()=>inDashboard&&running.Order.Count==4,"restore four tabs");
        OpenRunning(vm);
        await WaitNic(()=>running.Active==vm&&J.B(running.Rows[vm],"loaded"),"network cards");
        object row=running.Rows[vm];
        var cards=J.A(J.V(row,"cards"));
        if(J.S(row,"stand_id")!=id||cards.Length!=4||
           !cards.Any(c=>J.S(c,"id")=="lan"&&J.S(c,"choice")==expected&&J.B(c,"connected")))
            throw new Exception("Wrong stand, adapter count or VLAN in live dashboard: "+J.Json().Serialize(cards));
        if(!dashboard.Shortcut(Keys.Control|Keys.Tab)||running.Active==vm)throw new Exception("next tab");
        if(!dashboard.Shortcut(Keys.Control|Keys.Shift|Keys.Tab)||running.Active!=vm)throw new Exception("previous tab");
        Manager();
    }
    internal async Task CheckRoute(string id,string vm,string expected){
        await WaitNic(()=>!Busy&&State(vm)=="running","route states");
        NicControls(this).OfType<CheckBox>().Single(c=>c.Text=="Режим стендов").Checked=true;
        await WaitNic(()=>!standLoading&&stands.Any(s=>J.S(s,"id")==id),"route list");
        SelectStandFolder(stands.Single(s=>J.S(s,"id")==id));
        await WaitNic(()=>currentHotRoute!=null,"route read");
        if(J.S(currentHotRoute,"choice")!=expected||!J.B(currentHotRoute,"connected")||!hotCaption.Contains("DHCP"))
            throw new Exception("Unconfirmed route: "+hotCaption);
        ThemedSelector pick;
        using(var dialog=HotNetworkDialog(currentHotRoute,out pick)){
            dialog.Show(this);Application.DoEvents();
            var options=J.A(J.V(currentHotRoute,"targets"));
            if(pick.SelectedIndex<0||J.S(options[pick.SelectedIndex],"id")!=expected)
                throw new Exception("Wrong selected network");
            dialog.Close();
        }
        File.WriteAllText(Path.Combine(RootPath,"observed.json"),J.Json().Serialize(currentHotRoute));
    }
    internal async Task CheckRecovery(string id,string vm,bool refusal){
        await WaitNic(()=>!Busy&&State(vm)=="running","initial states");
        NicControls(this).OfType<CheckBox>().Single(c=>c.Text=="Режим стендов").Checked=true;
        await WaitNic(()=>!standLoading&&stands.Any(s=>J.S(s,"id")==id),"stand list");
        SelectStandFolder(stands.Single(s=>J.S(s,"id")==id));
        expandedStands.Add(id);
        RenderStands();
        Func<string,bool> caption=text=>standMemberStatusLabels[vm].Text.Contains(text)
            &&cards.Controls.OfType<StandMemberButton>().Any(b=>b.StandId==id&&b.VmName==vm&&b.Text.Contains(text));
        await WaitNic(()=>caption("Нужна сверка карты"),"pending card");
        if(id=="test"){
            ApplyStates(J.O(vm,"checking"));
            if(caption("Нужна сверка карты"))throw new Exception("Stale card");
            ApplyStates(await Backend.CallAsync("states"));
            await WaitNic(()=>caption("Нужна сверка карты"),"late VM state");
        }
        for(int pass=0;pass<2;pass++){
            var disclosure=NicControls(standDetail).OfType<ConfigurationDisclosure>().First(d=>d.Visible);
            disclosure.Expanded=true;
            var open=NicControls(standInspector).OfType<Button>().Single(b=>b.Text=="Временная карта");
            await WaitNic(()=>open.Visible&&open.Enabled,"action visible");
            open.PerformClick();
            Func<StandNicDialog> current=()=>Application.OpenForms.OfType<StandNicDialog>().SingleOrDefault();
            await WaitNic(()=>current()!=null&&current().Visible,"dialog");
            var dialog=current();
            var buttons=NicControls(dialog).OfType<Button>().ToList();
            var close=buttons.Single(b=>b.Text=="Закрыть");
            var submit=buttons.Single(b=>b.Text=="Сверить и очистить");
            await WaitNic(()=>close.ContainsFocus,"safe focus");
            if(pass==1){
                submit.PerformClick();
                await WaitNic(()=>!submit.Visible&&!Busy,"completion");
                string expected=refusal?"Тестовый отказ":"Порт свободен";
                if(!NicControls(dialog).Any(c=>c.Text.Contains(expected)))throw new Exception("Missing result: "+String.Join(" | ",NicControls(dialog).Select(c=>c.Text)));
                await WaitNic(()=>caption(refusal?"Нужна сверка карты":"Слот свободен"),"refreshed card");
            }
            if(pass==1&&!refusal){
                var logs=await Backend.CallAsync("logs",J.O("name",vm));
                if(J.A(J.V(logs,"events")).Count(x=>J.S(x,"text").Contains("Временная карта")&&J.S(x,"text").Contains("удалена"))!=1)
                    throw new Exception("Missing or repeated removal event");
            }
            typeof(Control).GetMethod("OnKeyDown",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)
                .Invoke(dialog,new object[]{new KeyEventArgs(Keys.Escape)});
            await WaitNic(()=>current()==null,"Escape");
            if(J.S(selectedStand,"id")!=id)throw new Exception("Selection changed");
        }
    }
}

static class NicRecoveryTests {
    [STAThread] static int Main(string[] args){
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Program.TestMode=true;
        int code=1;
        using(var main=new MainWindow(args[0],args[1])){
            main.StartPosition=FormStartPosition.Manual;
            main.Location=new Point(-4000,-4000);
            main.Shown+=async (sender,e)=>{
                try{if(args[4].StartsWith("pending:"))await main.CheckPendingDashboard(args[2],args[3],args[4].Substring(8));
                    else if(args[4].StartsWith("focus:"))await main.CheckFiveMachines(args[3],args[4].Substring(6));
                    else if(args[4]=="five")await main.CheckFiveMachines(args[3]);
                    else if(args[4].StartsWith("dashboard:"))await main.CheckLiveDashboard(args[2],args[3],args[4].Substring(10));
                    else if(args[4].StartsWith("route:"))await main.CheckRoute(args[2],args[3],args[4].Substring(6));
                    else await main.CheckRecovery(args[2],args[3],args[4]=="refuse");code=0;}
                catch(Exception ex){File.WriteAllText(Path.Combine(args[0],"gui-error.txt"),ex.ToString());}
                finally{
                    foreach(var dialog in Application.OpenForms.OfType<StandNicDialog>().ToArray())dialog.Close();
                    main.Close();
                }
            };
            Application.Run(main);
        }
        return code;
    }
}

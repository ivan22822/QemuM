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
                try{if(args[4].StartsWith("route:"))await main.CheckRoute(args[2],args[3],args[4].Substring(6));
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

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

static class SnapshotUiTests {
    sealed class Service : ISnapshotUiService {
        public bool Future;public bool Fail;public bool ExecuteFail;public int Calls;public object Catalog;public TaskCompletionSource<object> Pending;
        public bool Supports(string feature){return Future||feature=="create_live"||feature=="restore_start"||feature=="refresh";}
        public Task<object> Load(){if(Fail)throw new Exception("test unavailable");return Task.FromResult(Catalog);}
        public Task<object> Execute(SnapshotUiRequest request){Calls++;if(ExecuteFail)throw new Exception("uncertain result");return Pending==null?Task.FromResult((object)J.O()):Pending.Task;}
        public event Action<SnapshotUiProgress> Progress;
        public void Report(SnapshotUiProgress value){if(Progress!=null)Progress(value);}
    }
    static T Field<T>(object value,string name){if(value is SnapshotsWindow&&value.GetType().GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)==null)value=((SnapshotsWindow)value).View;return (T)value.GetType().GetField(name,BindingFlags.NonPublic|BindingFlags.Instance).GetValue(value);}
    static IEnumerable<Control> All(Control root){foreach(Control child in root.Controls){yield return child;foreach(var nested in All(child))yield return nested;}}
    static void Check(bool value,string message){if(!value)throw new Exception(message);}
    static void Capture(Form form,string path){form.Show();Application.DoEvents();using(var image=new Bitmap(form.Width,form.Height)){form.DrawToBitmap(image,new Rectangle(0,0,form.Width,form.Height));image.Save(path);} }
    // QueuePresentation awaits header preparation. WM_TIMER is dispatched by the
    // UI thread, so wall time since Show is not a completion signal.
    static void PumpUntil(Func<bool> ready,string phase){
        var watch=System.Diagnostics.Stopwatch.StartNew();
        while(!ready()){
            Application.DoEvents();
            if(ready())return;
            if(watch.ElapsedMilliseconds>=5000)throw new TimeoutException(phase);
            System.Threading.Thread.Sleep(5);
        }
    }

    static void CheckMotion(ReferenceOperationWindow window,string output){
        window.StartPosition=FormStartPosition.Manual;
        window.Location=new Point(-2200,-1400);
        Point target=window.Location;
        var entrance=window.Presentation;
        var surface=Field<OperationSurface>(window,"surface");
        var watch=System.Diagnostics.Stopwatch.StartNew();
        long frames=AnimationClock.Frames,shown=-1,presented=-1,finished=-1;
        double initial=-1,first=-1;
        int uiThread=System.Threading.Thread.CurrentThread.ManagedThreadId,presentationThread=-1;
        bool ownsHandle=false;
        window.Shown+=(s,e)=>{shown=watch.ElapsedMilliseconds;initial=window.Opacity;};
        entrance.Presented+=()=>{
            presentationThread=System.Threading.Thread.CurrentThread.ManagedThreadId;
            // A timer dispatch may restore the previous ambient context.
            // Verify the actual HWND owner, not the context type during WM_TIMER.
            ownsHandle=window.IsHandleCreated&&!window.InvokeRequired;
            first=window.Opacity;
            presented=watch.ElapsedMilliseconds;
        };
        try{
            window.Show();
            PumpUntil(()=>shown>=0,"operation window Shown");
            Check(initial==0,"native controls must be assembled at zero opacity");
            PumpUntil(()=>presented>=0,"first visible operation frame");
            Check(presentationThread==uiThread&&ownsHandle,"entrance must run on the WinForms thread");
            Check(first>0&&first<=1,"Presented must correspond to a visible frame");
            PumpUntil(()=>!entrance.Active,"operation entrance completion");
            finished=watch.ElapsedMilliseconds;
            Check(DialogEntrance.Duration==300&&entrance.Progress==1,"300ms entrance must complete");
            Check(window.Opacity==1,"operation window must reach full opacity");
            Check(window.Location==target,"operation window must restore requested native bounds");

            surface.Report("one",1,4);
            PumpUntil(()=>surface.DisplayProgress>0,"operation progress start");
            Check(surface.DisplayProgress<.25,"180ms operation transition has intermediate frames");
            PumpUntil(()=>surface.DisplayProgress==.25,"operation progress endpoint");
        }finally{
            File.WriteAllText(Path.Combine(output,"snapshot-motion.txt"),String.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "shown={0} initial={1} presented={2} first={3} finished={4} elapsed={5} frames={6} dpi={7} reduced={8} active={9} progress={10} opacity={11} target={12} actual={13} bar={14} ui={15} presentedThread={16} ownsHandle={17}",
                shown,initial,presented,first,finished,watch.ElapsedMilliseconds,AnimationClock.Frames-frames,
                window.DeviceDpi,MotionPaint.Reduced,entrance.Active,entrance.Progress,window.Opacity,target,window.Location,surface.DisplayProgress,uiThread,presentationThread,ownsHandle));
        }
    }
    static void CheckZipRestore(){
        var calls=new List<string>();
        bool conflict=true;
        int polls=0;
        string selected=null;
        Func<string,object,Task<object>> rpc=(command,arguments)=>{
            calls.Add(command);
            if(command=="zip_restore_preview")return Task.FromResult<object>(
                J.O("detail",conflict?"Имя занято":"disk-0.qcow2","operation_id",conflict?"":"op",
                    "conflicts",conflict?new object[]{"Имя занято"}:new object[0]));
            if(command=="snapshot_job_status"){
                if(polls++==0)return Task.FromResult<object>(J.O("phase","Проверка","completed",2097152,"total",4194304,"can_cancel",true));
                return Task.FromResult<object>(J.O("done",true,"result",J.O("name","copy")));
            }
            return Task.FromResult<object>(J.O());
        };
        using(var dialog=new ZipRestoreDialog(rpc,value=>selected=value)){
            dialog.Show();Application.DoEvents();
            Field<FieldInput>(dialog,"machine").Text="Bad Name";
            dialog.Preview().GetAwaiter().GetResult();
            Check(calls.Count==0&&dialog.feedback.Hint.ForeColor==Theme.Red,"ZIP inline validation");
            Field<FieldInput>(dialog,"machine").Text="copy";
            dialog.Preview().GetAwaiter().GetResult();
            var view=Field<ScrollSurface>(dialog,"view");
            Check(view.ScrollOffset==view.ScrollBar.Maximum,"ZIP preview result visible");
            Check(!Field<Button>(dialog,"apply").Enabled&&Field<ThemedEditor>(dialog,"details").Text.Contains("занято"),"ZIP conflict");
            dialog.CancelJob().GetAwaiter().GetResult();
            Check(calls.SequenceEqual(new[]{"zip_restore_preview"})&&selected==null,"ZIP cancel before write");
        }
        conflict=false;
        using(var dialog=new ZipRestoreDialog(rpc,value=>selected=value)){
            dialog.Show();Application.DoEvents();
            Field<FieldInput>(dialog,"machine").Text="copy";
            dialog.Preview().GetAwaiter().GetResult();
            Check(Field<Button>(dialog,"apply").Enabled&&Field<ThemedEditor>(dialog,"details").Text.Contains("disk-0"),"ZIP preview");
            Field<FieldInput>(dialog,"target").Text="changed";
            var view=Field<ScrollSurface>(dialog,"view");
            Check(view.ScrollOffset==view.ScrollBar.Maximum,"ZIP preview result visible");
            Check(!Field<Button>(dialog,"apply").Enabled&&!dialog.feedback.Summary.Visible,"ZIP stale plan");
            dialog.Preview().GetAwaiter().GetResult();
            var job=dialog.Restore();
            Check(!job.IsCompleted&&dialog.feedback.Bar.Value==50&&dialog.feedback.Status.Text.Contains("2 МБ из 4 МБ")&&Field<ThemedEditor>(dialog,"details").Text.Contains("disk-0"),"ZIP progress");
            var limit=DateTime.UtcNow.AddSeconds(5);
            while(!job.IsCompleted&&DateTime.UtcNow<limit){Application.DoEvents();System.Threading.Thread.Sleep(10);}
            Check(job.Status==TaskStatus.RanToCompletion&&selected=="copy","ZIP result");
        }
    }
    [STAThread]static int Main(string[] args){
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Program.TestMode=true;
        try{
            CheckZipRestore();
            var entry=new SnapshotUiEntry(J.O("id","one","name","Точка до обновления","date",1700000000));
            var catalog=J.O("online",false,"vm_state","stopped","rows",new object[]{entry.Raw,J.O("id","two","name","RAM · длинное название виртуальной машины для проверки переноса","kind","ram","date",1700000001)},"operations",new object[]{J.O("id","op1","phase","Проверка дисков")});
            var service=new Service{Catalog=catalog};
            Check(!SnapshotUiText.IsStopped(J.O()),"unknown state must not allow restore");
            foreach(string action in new[]{"create","edit","restore","delete","export","schedule","recover","protect","adopt"}){
                using(var dialog=new SnapshotOperationDialog(service,action,entry,catalog)){
                    var fields=Field<Dictionary<string,Control>>(dialog,"fields");
                    if(action=="create"){var protect=All(dialog).OfType<Button>().Single(b=>b.Text=="Защитить от удаления");Check(!protect.Enabled&&!String.IsNullOrEmpty(protect.AccessibleDescription)&&!fields.ContainsKey("protected"),"creation protection is explanatory only and never adds unsupported RPC options");}
                    if(fields.ContainsKey("confirm"))fields["confirm"].Text=entry.Name;
                    if(action=="recover")fields["operation_id"].Text="op1";
                    Check(action=="restore"?dialog.ValidateOptions()==null:dialog.ValidateOptions()!=null,"legacy capability gate: "+action);
                    Capture(dialog,Path.Combine(args[0],"snapshot-"+action+".png"));dialog.Close();
                }
            }
            Check(service.Calls==0,"opening and cancelling forms must never execute");
            using(var dialog=new SnapshotOperationDialog(service,"create",entry,catalog)){
                dialog.Show();Application.DoEvents();var fields=Field<Dictionary<string,Control>>(dialog,"fields");
                fields["label"].Focus();Control before=dialog.ActiveControl;dialog.SelectNextControl(before,true,true,true,true);Check(dialog.ActiveControl!=before,"Tab traversal moves from the input");
                typeof(Form).GetMethod("ProcessDialogKey",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(dialog,new object[]{Keys.Escape});
                Check(!dialog.Visible&&dialog.DialogResult!=DialogResult.OK,"Escape cancels without sending RPC");
            }
            foreach(string vmState in new[]{"stopped","running","paused","unknown"})using(var stateWindow=new SnapshotsWindow(service,"test",J.O("vm_state",vmState,"online",vmState=="running"||vmState=="paused","rows",new[]{entry.Raw}))){
                stateWindow.Show();Application.DoEvents();Check(Field<Button>(stateWindow,"restore").Enabled==(vmState=="stopped"),"disk restore gate: "+vmState);stateWindow.Close();
            }
            using(var host=new SmoothForm{ClientSize=new Size(1000,440)}){
                var compactEntry=J.O("id","compact","name","Снимок 2026-10-22 15:07","description","Перед обновлением системы. Можно вернуться к рабочей конфигурации.","date",1792670820);
                using(var view=new SnapshotCatalogView(service,"test",J.O("vm_state","stopped","rows",new[]{compactEntry}),false,true)){
                    host.Controls.Add(view);host.Show();Application.DoEvents();
                    var searchInput=Field<FieldInput>(view,"search");var type=Field<ThemedSelector>(view,"filter");
                    Check(searchInput.Top==type.Top&&searchInput.Height==type.Height,"snapshot search and filter share exact vertical bounds");Check(searchInput.CornerRadius==Theme.ControlRadius&&type.CornerRadius==Theme.ControlRadius,"snapshot toolbar uses the shared control radius");
                    var details=Field<SnapshotDetailsCard>(view,"detail");var viewport=Field<ScrollSurface>(view,"detailScroll");
                    Check(details.Height<=viewport.ClientSize.Height,"snapshot details and normal description fit without vertical scrolling");
                    using(var image=WindowFrame.Capture(host))image.Save(Path.Combine(args[0],"snapshots-compact-layout.png"));
                    details.ShowEntry(new SnapshotUiEntry(J.O("id","short","name","Снимок 2026-10-22 15:07")));Application.DoEvents();
                    Check(details.Height==details.GetPreferredSize(new Size(details.Width,0)).Height,"selecting a snapshot without description recomputes card height without resizing the window");
                    using(var image=WindowFrame.Capture(host))image.Save(Path.Combine(args[0],"snapshots-card-spacing.png"));
                    details.ShowEntry(new SnapshotUiEntry(compactEntry));Application.DoEvents();Check(details.Height==details.GetPreferredSize(new Size(details.Width,0)).Height,"switching back restores space for description without clipping");
                    searchInput.Text="nothing matches";Application.DoEvents();var emptyPanel=Field<SnapshotUiList>(view,"list").Parent;Check(emptyPanel is RoundedZone&&((RoundedZone)emptyPanel).Plain&&emptyPanel.Margin.Right==0,"flat empty snapshot surface reaches the toolbar right edge");
                    using(var image=WindowFrame.Capture(host))image.Save(Path.Combine(args[0],"snapshots-empty-layout.png"));host.Close();
                }
            }
            var many=new List<object>();for(int index=0;index<200;index++)many.Add(J.O("id","long-"+index,"name",new String('Ж',120)+index,"description",new String('Д',4000),"state",index==199?"partial":"ready"));
            using(var window=new SnapshotsWindow(service,"test",J.O("vm_state","stopped","rows",many.ToArray()))){
                window.ClientSize=new Size(850,620);Capture(window,Path.Combine(args[0],"snapshots-long-catalog.png"));Check(Field<SnapshotUiList>(window,"list").Items.Count==200,"long catalogue remains navigable");window.Close();
            }
            using(var dialog=new SnapshotPlanDialog("Будут сохранены диски:\r\nДиск системы\r\nДиск данных\r\n\r\nISO не включается. Только диски, без RAM.")){
                Capture(dialog,Path.Combine(args[0],"snapshot-plan.png"));dialog.Close();Check(dialog.DialogResult!=DialogResult.OK,"plan close is cancellation");
            }
            service.Future=true;
            using(var export=new SnapshotOperationDialog(service,"export",null,J.O("vm_state","stopped"))){
                var fields=Field<Dictionary<string,Control>>(export,"fields");Check(((ThemedSelector)fields["export_scope"]).SelectedIndex==1,"empty catalogue defaults to exporting current disks");fields["path"].Text=Path.Combine(args[0],"not-created.zip");Check(export.ValidateOptions()==null,"current disk export requires no snapshot selection");
            }
            using(var dialog=new SnapshotOperationDialog(service,"create",entry,catalog)){
                var fields=Field<Dictionary<string,Control>>(dialog,"fields");fields["label"].Text="Мой снимок";fields["description"].Text="Первая строка\r\nВторая строка";((ThemedSelector)fields["kind"]).SelectedIndex=1;
                dialog.Show();Application.DoEvents();Field<Button>(dialog,"apply").PerformClick();
                Check(dialog.Request!=null&&!dialog.Request.Options.ContainsKey("protected")&&J.S(dialog.Request.Options,"kind")=="ram"&&J.S(dialog.Request.Options,"description").Contains("\n"),"future service receives semantic options and Unicode");
            }
            var protectedEntry=new SnapshotUiEntry(J.O("name","checkpoint","protected",true));
            using(var dialog=new SnapshotOperationDialog(service,"delete",protectedEntry,catalog))Check(dialog.ValidateOptions()!=null,"protected point cannot be deleted");
            using(var dialog=new SnapshotOperationDialog(service,"delete",entry,catalog)){
                var fields=Field<Dictionary<string,Control>>(dialog,"fields");
                Check(!fields.ContainsKey("confirm")&&dialog.ValidateOptions()==null,"snapshot deletion does not require typing its name");
                dialog.Show();Application.DoEvents();
                bool cancelled=false,confirmed=false;
                using(var timer=new System.Windows.Forms.Timer{Interval=25}){
                    timer.Tick+=(s,e)=>{
                        var popup=Application.OpenForms.Cast<Form>().FirstOrDefault(f=>f.Text=="Подтверждение удаления");
                        if(popup==null)return;
                        if(!cancelled){cancelled=true;All(popup).OfType<Button>().Single(b=>b.Text=="Отмена").PerformClick();}
                        else{confirmed=true;timer.Stop();All(popup).OfType<Button>().Single(b=>b.Text=="Удалить").PerformClick();}
                    };
                    timer.Start();
                    Field<Button>(dialog,"apply").PerformClick();
                    Check(cancelled&&dialog.Request==null,"cancelling confirmation popup keeps delete dialog open without request");
                    Field<Button>(dialog,"apply").PerformClick();
                    timer.Stop();
                }
                Check(confirmed&&dialog.DialogResult==DialogResult.OK&&dialog.Request!=null&&dialog.Request.Action=="delete","confirming popup completes snapshot delete request");
            }
            using(var window=new SnapshotsWindow(service,"test",catalog)){
                Capture(window,Path.Combine(args[0],"snapshots-catalog.png"));
                var list=Field<SnapshotUiList>(window,"list");Check(list.Items.Count==2,"catalog rows");
                Field<FieldInput>(window,"search").Text="обновления";Check(list.Items.Count==1,"search works");
                Field<FieldInput>(window,"search").Text="";((ThemedSelector)Field<ThemedSelector>(window,"filter")).SelectedIndex=2;Check(list.Items.Count==1,"RAM filter works");
                service.Fail=true;window.Reload().GetAwaiter().GetResult();Check(!Field<Button>(window,"restore").Enabled,"read failure blocks mutation");
                Capture(window,Path.Combine(args[0],"snapshots-error.png"));service.Fail=false;window.Reload().GetAwaiter().GetResult();
                window.ClientSize=new Size(850,620);Capture(window,Path.Combine(args[0],"snapshots-narrow.png"));window.Close();
            }
            foreach(string mode in new[]{"details","history","config","help"})using(var dialog=new SnapshotInformationDialog(mode,entry,catalog)){Capture(dialog,Path.Combine(args[0],"snapshot-info-"+mode+".png"));dialog.Close();}
            Check(service.Calls==0,"read-only interactions do not execute");
            using(var window=new SnapshotsWindow(service,"test",catalog)){
                window.Show();Application.DoEvents();service.Pending=new TaskCompletionSource<object>();
                var operation=window.Perform(new SnapshotUiRequest("create"));
                service.Report(new SnapshotUiProgress{OperationId="op1",Phase="Проверка",Done=1,Total=4,CanCancel=true});
                Check(Field<Label>(window,"note").Text.Contains("25%")&&Field<Button>(window,"cancel").Visible,"real progress and capability-gated cancellation");
                var operationView=Field<ReferenceOperationWindow>(window,"operationWindow");var surface=Field<OperationSurface>(operationView,"surface");var phaseRows=Field<FlowLayoutPanel>(operationView,"phases");var phaseRow=phaseRows.Controls[0];Check(!phaseRow.Controls.OfType<PictureBox>().Single().Visible,"current phase index is not covered by an empty icon");Check(phaseRow.Controls.OfType<Label>().All(label=>label.Font.FontFamily.Name.StartsWith("Unbounded")),"operation phase typography matches the reference");Check(surface.Determinate&&Field<TrackedWord>(surface,"word").Word=="SAVING","real create progress remains pending until backend confirmation");var until=DateTime.UtcNow.AddMilliseconds(650);while(DateTime.UtcNow<until){Application.DoEvents();System.Threading.Thread.Sleep(10);}Check(Math.Abs(surface.DisplayProgress-.25)<.001,"progress reaches the backend value and never runs a simulated four-step clock");Capture(operationView,Path.Combine(args[0],"operation-real-progress.png"));
                window.Close();Check(!window.IsDisposed,"busy window cannot interrupt worker");
                service.Pending.SetResult(J.O());Application.DoEvents();Check(operation.IsCompleted,"async operation completes");Check(Field<TrackedWord>(surface,"word").Word=="SAVED"&&Field<Button>(operationView,"close").Enabled,"confirmed completion unlocks close and shows SAVED");service.Pending=null;
                service.ExecuteFail=true;window.Perform(new SnapshotUiRequest("create")).GetAwaiter().GetResult();
                Check(!window.IsDisposed&&!Field<Button>(window,"create").Enabled&&Field<Label>(window,"note").Text.Contains("не подтверждена"),"uncertain operation remains visible and requires refresh");
                service.ExecuteFail=false;window.Reload().GetAwaiter().GetResult();window.Close();
            }
            foreach(float scale in new[]{1.25F,1.5F,2F})using(var window=new SnapshotsWindow(service,"test",catalog)){
                window.Scale(new SizeF(scale,scale));Capture(window,Path.Combine(args[0],"snapshots-scale-"+scale.ToString(System.Globalization.CultureInfo.InvariantCulture)+".png"));window.Close();
            }
            if(!MotionPaint.Reduced){
                Program.TestMode=false;using(var animated=new ReferenceOperationWindow("motion test",()=>Task.FromResult(0))){
                    CheckMotion(animated,args[0]);
                    animated.Finish("completed","confirmed");animated.Close();
                }Program.TestMode=true;
            }
            File.WriteAllText(Path.Combine(args[0],"snapshot-ui-results.txt"),"Passed: capability gates, forms, semantic request, protection, search/filter, read failure/retry, read-only dialogs. Screenshots generated.");return 0;
        }catch(Exception error){File.WriteAllText(Path.Combine(args[0],"snapshot-ui-error.txt"),error.ToString());return 1;}
    }
}

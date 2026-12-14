using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

static class InputStyleTests {
    static readonly List<string> checks=new List<string>();
    [DllImport("user32.dll")]static extern IntPtr SendMessage(IntPtr window,int message,IntPtr wParam,IntPtr lParam);
    [DllImport("user32.dll")]static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")]static extern bool AreDpiAwarenessContextsEqual(IntPtr first,IntPtr second);
    static T Field<T>(object owner,string name){return (T)owner.GetType().GetField(name,BindingFlags.NonPublic|BindingFlags.Instance).GetValue(owner);}
    static IEnumerable<Control> All(Control parent){foreach(Control child in parent.Controls){yield return child;foreach(var nested in All(child))yield return nested;}}
    static void Check(bool condition,string label){if(!condition)throw new Exception(label);checks.Add(label);}
    static void Save(Form form,string path){Application.DoEvents();using(var image=new Bitmap(form.Width,form.Height)){form.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));image.Save(path);}}
    static Rectangle Screen(Control control){return control.RectangleToScreen(control.ClientRectangle);}
    [STAThread]static int Main(string[] args){
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Program.TestMode=true;
        try{
            using(var card=new LibraryCard("long-id","Длинное название виртуальной машины для проверки переноса",Theme.Accent)){card.Width=150;Check(card.Height>52&&card.AccessibleName.Contains("Длинное название"),"long machine name gains a second line and remains accessible");}
            using(var choice=new ChoiceDialog("Источник загрузки",new[]{"Виртуальный диск","Установочный / Live ISO"})){
                choice.Show();Application.DoEvents();var list=All(choice).OfType<ThemedList>().Single();Check(list.Height>=2*list.ItemHeight,"both boot sources fit in the choice dialog");Check(choice.AcceptButton!=null&&choice.CancelButton!=null,"boot choice supports accept and cancel keys");choice.Close();
            }
            using(var main=new MainWindow(args[0],null,true,false)){
                main.Demo();
                using(var create=new CreateDialog(main,new object[0])){
                    create.Show();create.ClientSize=new Size(800,580);Application.DoEvents();
                    var common=Field<PageDeck>(create,"tabs").Pages.First();var scroll=All(common).OfType<ScrollSurface>().Single();
                    Check(scroll.ScrollBar.Visible&&!All(common).OfType<ScrollableControl>().Any(control=>control.AutoScroll),"creation form uses themed scrolling without white native scrollbars");
                    var shortName=Field<FieldInput>(create,"name");var shortHint=Field<Label>(create,"nameHint");
                    shortName.Text="Ubuntu";Application.DoEvents();Check(shortHint.ForeColor==Theme.Red&&shortHint.Text.Contains("заглавные"),"uppercase VM short name explains why it is invalid");
                    shortName.Text="убунту";Application.DoEvents();Check(shortHint.ForeColor==Theme.Red&&shortHint.Text.Contains("кириллица"),"Cyrillic VM short name explains why it is invalid");
                    shortName.Text="my vm";Application.DoEvents();Check(shortHint.ForeColor==Theme.Red&&shortHint.Text.Contains("пробелы"),"spaces in VM short name explain why it is invalid");
                    shortName.Text="1ubuntu";Application.DoEvents();Check(shortHint.ForeColor==Theme.Red&&shortHint.Text.Contains("начинаться"),"leading digit in VM short name explains why it is invalid");
                    shortName.Text="ubuntu-lab";Application.DoEvents();Check(shortHint.ForeColor==Theme.Green,"valid lowercase VM short name is confirmed");
                    scroll.ScrollOffset=scroll.ScrollBar.Maximum;Save(create,Path.Combine(args[0],"create-form-themed-scroll.png"));create.Close();
                }
                using(var deletion=new DeleteDialog(main,J.O("name","test","token","preview","remove_files",false,"files",new[]{"test.json"}))){
                    deletion.Show();var saveBackup=Field<CheckBox>(deletion,"saveBackup");var confirm=Field<FieldInput>(deletion,"confirm");var backup=Field<FieldInput>(deletion,"backup");var remove=Field<Button>(deletion,"delete");
                    Check(!saveBackup.Checked&&!backup.Enabled,"parameter backup starts unchecked with its name input disabled");
                    confirm.Text="test";Check(remove.Enabled&&remove.Text=="Убрать из списка","unregister without default backup enables confirmation on exact name");
                    saveBackup.Checked=true;Check(backup.Enabled&&!remove.Enabled,"checking parameter backup enables and requires its name");
                    saveBackup.Checked=false;confirm.Text="tes";Check(!remove.Enabled,"unregister without backup still rejects a partial name");
                    Save(deletion,Path.Combine(args[0],"unregister-options.png"));deletion.Close();
                }
            }
            ExtraExample captured=null;
            using(var form=new Form())using(var help=new ExtraHelpView(example=>captured=example)){
                Theme.Form(form,1000,730);form.Controls.Add(help);form.Show();Field<FieldInput>(help,"search").Text="клавиши Windows";Application.DoEvents();
                All(help).OfType<Button>().Single(button=>button.Text=="Вставить пример").PerformClick();
                Check(captured!=null&&captured.Args.Contains("qemu-vdagent,id=vdagent,clipboard=on,mouse=off")&&captured.Args.Contains("gtk,clipboard=on"),"clipboard help inserts the complete requested GTK and vdagent example");
                Check(Field<ThemedEditor>(help,"body").Text.Contains("Ctrl+Alt+G"),"clipboard help explains releasing keyboard capture");
                Save(form,Path.Combine(args[0],"clipboard-help.png"));form.Close();
            }
            using(var main=new MainWindow(args[0],null,true,false)){
                main.Show();main.Demo();Application.DoEvents();
                var search=Field<FieldInput>(main,"search");Check(search.Visible,"search is available in the library header");
                search.Text="ubuntu-server";Application.DoEvents();
                Check(Field<FlowLayoutPanel>(main,"cards").Controls.OfType<LibraryCard>().Count()==1,"search filters the machine library");
                search.Text="";Application.DoEvents();
                Check(search.Visible&&Field<FlowLayoutPanel>(main,"cards").Controls.OfType<LibraryCard>().Count()==4,"clearing the visible search restores the library");
                var keyboardCard=Field<FlowLayoutPanel>(main,"cards").Controls.OfType<LibraryCard>().First();
                keyboardCard.Focus();
                var down=Message.Create(keyboardCard.Handle,0x100,new IntPtr((int)Keys.Down),new IntPtr(1));
                Check(keyboardCard.PreProcessMessage(ref down)&&Field<string>(main,"selected")=="ubuntu-server","Down selects the next machine card");
                main.OpenPanel("ubuntu-desktop");
                Check(AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(),new IntPtr(-4)),"Windows Forms process uses PerMonitorV2 instead of bitmap scaling");
                foreach(string state in new[]{"shutdown","stopped","running","error"}){
                    main.ApplyStates(J.O("ubuntu-desktop",state));Application.DoEvents();
                    Check(main.Visible&&Field<Label>(main,"status").Text==Theme.State(state),"main VM workspace remains visible and updates its state: "+state);
                }
                Check(Field<Button>(main,"startButton").Enabled,"restart after an error remains available with a warning");
                main.ApplyStates(J.O("ubuntu-desktop","stopped"));Application.DoEvents();
                Check(Field<Button>(main,"startButton").Enabled,"restart becomes available after the stopped state is confirmed");
                Save(main,Path.Combine(args[0],"vm-main-after-stop.png"));main.Close();
            }
            using(var main=new MainWindow(args[0],null,false,false)){
                main.Show();main.Demo();main.ApplyStates(J.O("ubuntu-desktop","stopped"));Application.DoEvents();
                var start=Field<Button>(main,"startButton");Check(start.Enabled,"confirmed stopped state permits start");
                typeof(MainWindow).GetField("stateReadFailed",BindingFlags.NonPublic|BindingFlags.Instance).SetValue(main,true);
                typeof(MainWindow).GetMethod("SelectVm",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(main,new object[]{"ubuntu-desktop"});Application.DoEvents();
                Check(!start.Enabled&&Field<Label>(main,"status").Text.Contains("не подтверждён"),"failed status refresh disables start and marks the previous state unconfirmed");
                main.ApplyStates(J.O("ubuntu-desktop","stopped"));Application.DoEvents();Check(start.Enabled,"successful state refresh restores start");main.Close();
            }
            using(var form=new Form())using(var summary=new ResourceSummary()){
                Theme.Form(form,670,220);summary.Dock=DockStyle.Top;form.Controls.Add(summary);form.Show();
                string title="WHPX · аппаратное ускорение — длинное название пользовательского профиля";
                summary.ShowData(J.O("ram_mb",4096,"cores",4,"launch_profile","whpx","launch_profile_label",title),true);Application.DoEvents();
                var value=Field<Label>(summary,"profile");var tooltip=Field<ToolTip>(summary,"profileTip");
                Check(value.Text=="WHPX"&&!value.AutoSize&&value.Bottom<=summary.Height,"resource acceleration stays on one line inside the summary");
                Check(tooltip.GetToolTip(value)==title,"full profile name remains available without expanding the resource row");
                summary.ShowData(J.O("ram_mb",4096,"cores",4,"launch_profile","custom-example","launch_profile_label",title,"launch_profile_settings",J.O("accelerator","tcg")),true);
                Check(value.Text=="TCG","custom profile resource shows its selected accelerator");
                Save(form,Path.Combine(args[0],"resource-summary-layout.png"));form.Close();
            }
            using(var main=new MainWindow(args[0],null,true,false))using(var doctor=new DoctorWindow(main,J.O("checks",Enumerable.Range(0,25).Select(index=>J.O("title","Проверка "+index,"scope","host","state","ok","detail","Строка диагностики\r\nДополнительные сведения")).ToArray()))){
                doctor.Show();Application.DoEvents();var scroll=All(doctor).OfType<ScrollSurface>().Single();
                Check(scroll.ScrollBar.Visible&&scroll.ScrollBar.Maximum>0&&!All(doctor).OfType<ScrollableControl>().Any(control=>control.AutoScroll),"Doctor uses a themed scrollbar without native white scroll chrome");
                scroll.ScrollOffset=scroll.ScrollBar.Maximum;Application.DoEvents();
                Check(scroll.ScrollOffset>0,"Doctor report can scroll to its last checks");
                Save(doctor,Path.Combine(args[0],"doctor-scroll.png"));doctor.Close();
            }
            string folder=Path.Combine(Path.GetTempPath(),"QemuM test disks");
            Check(Theme.DiskPickerInitialFolder("")==null&&Theme.DiskPickerInitialFolder("   ")==null,"empty new disk field opens folder picker without parsing an empty path");
            Check(Theme.DiskPickerInitialFolder("\0")==null&&Theme.DiskPickerInitialFolder("bad:path:here")==null,"malformed initial disk path does not prevent choosing a replacement folder");
            Check(Theme.DiskPickerInitialFolder(args[0])==Path.GetFullPath(args[0]),"existing folder is retained as the picker starting location");
            Check(Theme.DiskPickerInitialFolder(Path.Combine(args[0],"new disk.qcow2"))==Path.GetFullPath(args[0]),"disk filename initializes the picker to its existing parent folder");
            Check(Theme.NewDiskPath(folder,"ubuntu-desktop")==Path.Combine(folder,"ubuntu-desktop.qcow2"),"new disk folder selection generates a predictable filename");
            bool traversal=false;try{Theme.NewDiskPath(folder,"../outside");}catch(InvalidOperationException){traversal=true;}Check(traversal,"generated disk name cannot escape the selected folder");
            using(var form=new Form())using(var field=Theme.Input()){
                Theme.Form(form,500,200);field.Dock=DockStyle.Top;form.Controls.Add(field);form.Show();Application.DoEvents();
                string value="C:\\Test Data\\Лаборатория\\диск,копия.qcow2";field.Text=value;
                Check(field.Text==value&&field.Height==40&&field.Input.BorderStyle==BorderStyle.None,"single-line field uses shared height and preserves Unicode spaces commas and slashes");
                field.Input.SelectAll();SendMessage(field.Input.Handle,0x102,new IntPtr((int)'Z'),new IntPtr(1));field.Input.Undo();Check(field.Text==value,"styled input retains native selection editing and undo");
            }
            using(var adapter=new NetworkAdapterDialog(J.A(J.V(LaunchSettingsUi.Defaults(),"network_adapters"))[0])){
                adapter.Show();var fields=All(adapter).OfType<FieldInput>().ToArray();
                Check(fields.Length>=9&&fields.All(field=>field.Height==40),"network fields and numeric input share the selector height");Save(adapter,Path.Combine(args[0],"input-style-network.png"));adapter.Close();
            }
            using(var dialog=new ExtraArgsDialog("-device usb-tablet")){
                dialog.Show();Check(dialog.Editor.BorderVisible&&dialog.Editor.Padding.Left>=12,"standalone extra args editor has the shared frame and comfortable text padding");
                Save(dialog,Path.Combine(args[0],"input-style-extra-editor.png"));dialog.Close();
            }
            using(var form=new Form())using(var help=new ExtraHelpView(example=>{})){
                Theme.Form(form,800,620);form.Controls.Add(help);form.Show();Application.DoEvents();
                var search=Field<FieldInput>(help,"search");var examples=Field<ThemedSelector>(help,"examples");var body=Field<ThemedEditor>(help,"body");var insert=Field<Button>(help,"insertButton");
                search.Text="hostfwd";Application.DoEvents();
                Check(body.ReadOnly&&search.SearchIcon,"help article is read-only and search uses the same styled field");
                Check(Screen(insert).Top-Screen(examples).Bottom>=12,"example selector is separated from action buttons");
                Save(form,Path.Combine(args[0],"input-style-help.png"));
                Check(examples.Parent.Height<220,"example card shrinks to its content without an empty lower half");
                Save(form,Path.Combine(args[0],"input-style-help.png"));
                form.MinimumSize=new Size(560,400);form.ClientSize=new Size(620,500);Application.DoEvents();
                Save(form,Path.Combine(args[0],"input-style-help-narrow.png"));
                Check(Screen(insert).Top>=Screen(examples).Bottom+12&&Screen(examples).Right<=Screen(form).Right,"narrow help layout keeps examples and actions apart and within the window");
                Save(form,Path.Combine(args[0],"input-style-help-narrow.png"));
                search.Text="this-topic-does-not-exist";Application.DoEvents();Check(!examples.Enabled&&!insert.Enabled,"empty search disables unavailable example actions");
                search.Clear();Check(Field<ThemedList>(help,"topics").Items.Count>0&&insert.Enabled,"clearing search restores topics and available examples");form.Close();
            }
            File.WriteAllText(Path.Combine(args[0],"input-style-results.json"),J.Json().Serialize(J.O("passed",checks.Count,"checks",checks)));return 0;
        }catch(Exception error){File.WriteAllText(Path.Combine(args[0],"input-style-results.json"),J.Json().Serialize(J.O("passed",checks.Count,"error",error.ToString())));return 1;}
    }
}

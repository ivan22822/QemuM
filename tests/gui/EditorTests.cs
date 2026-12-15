using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

static class EditorTests {
    static readonly List<string> checks=new List<string>();
    [DllImport("user32.dll")]static extern int GetWindowLong(IntPtr window,int index);
    [DllImport("user32.dll")]static extern IntPtr SendMessage(IntPtr window,int message,IntPtr wParam,IntPtr lParam);
    static void Check(bool condition,string name){if(!condition)throw new Exception(name);checks.Add(name);}
    [STAThread]static int Main(string[] args){
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Program.TestMode=true;
        try{
            int moveCalls=0;
            using(var wizard=new VBoxMoveDialog((command,request)=>{
                Check(command=="vbox_transfer_preview","VirtualBox preview only");
                Check(!J.B(request,"offline")&&!J.B(request,"qga"),"VirtualBox explicit consent");
                moveCalls++;
                return System.Threading.Tasks.Task.FromResult<object>(J.O("detail","Нужна проверка","conflicts",new[]{"Сеть"},"operation_id",""));
            },value=>{throw new Exception("Unexpected import");})){
                wizard.Show();Application.DoEvents();
                var input=(FieldInput)typeof(VBoxMoveDialog).GetField("machine",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).GetValue(wizard);
                input.Text="Bad Name";wizard.Preview().GetAwaiter().GetResult();
                Check(moveCalls==0&&wizard.feedback.Hint.ForeColor==Theme.Red,"VirtualBox inline validation");
                input.Text="copy";wizard.Preview().GetAwaiter().GetResult();
                Check(Backend.ReadOnlyCommand("vbox_transfer_preview")&&Backend.ReadOnlyCommand("vbox_transfer_status")&&!Backend.ReadOnlyCommand("vbox_transfer"),"VirtualBox queue classification");
                var view=(ScrollSurface)typeof(VBoxMoveDialog).GetField("view",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).GetValue(wizard);
                Check(view.ScrollOffset==view.ScrollBar.Maximum,"VirtualBox preview result visible");
                var field=typeof(VBoxMoveDialog).GetField("apply",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
                Check(!((Button)field.GetValue(wizard)).Enabled,"VirtualBox conflicts block import");
                var offline=(CheckBox)typeof(VBoxMoveDialog).GetField("offline",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).GetValue(wizard);
                Check(offline.Enabled&&offline.AutoCheck&&offline.TabStop,"VirtualBox unlocks after preview");
                wizard.CancelJob().GetAwaiter().GetResult();
                Check(moveCalls==1,"VirtualBox cancellation before writes");
            }
            using(var form=new Form())using(var editor=Theme.Editor()){
                Theme.Form(form,450,250);form.Controls.Add(editor);form.Show();Application.DoEvents();
                string text=String.Join("\r\n",Enumerable.Range(0,2500).Select(index=>index+" · Кириллица, путь с пробелами C:\\VM Logs\\file.txt"));
                editor.Text=text;Application.DoEvents();
                Check(editor.Text==text,"editor preserves Unicode paths and exact line endings");
                Check((GetWindowLong(editor.Input.Handle,-16)&0x300000)==0,"native edit has neither system scrollbar");
                Check(editor.ScrollBar.Visible&&editor.ScrollBar.Maximum>0,"long text exposes the themed scrollbar");
                editor.ScrollBar.Value=100;Application.DoEvents();
                Check(SendMessage(editor.Input.Handle,0xCE,IntPtr.Zero,IntPtr.Zero).ToInt32()>0,"drag position scrolls native text content");
                editor.ScrollBar.Value=0;SendMessage(editor.Input.Handle,0x20A,new IntPtr(-120<<16),IntPtr.Zero);Application.DoEvents();
                Check(editor.ScrollBar.Value>0||SystemInformation.MouseWheelScrollLines==0,"wheel over text scrolls and updates its themed thumb");
                editor.Input.SelectionStart=0;editor.Input.SelectionLength=1;editor.Input.Focus();SendMessage(editor.Input.Handle,0x102,new IntPtr((int)'Z'),new IntPtr(1));
                Check(editor.Input.CanUndo,"native editing retains undo");editor.Input.Undo();Check(editor.Text==text,"undo restores the exact original content");
                form.ClientSize=new Size(780,400);Application.DoEvents();Check(editor.Text==text,"word wrapping and resizing do not rewrite the text");
                editor.SelectionStart=editor.TextLength;editor.ScrollToCaret();Check(editor.ScrollBar.Value>0,"log autoscroll follows the native caret");
                editor.Clear();Application.DoEvents();Check(!editor.ScrollBar.Visible,"empty text has no scroll thumb");
                form.Close();
            }
            using(var form=new Form())using(var list=new ThemedList()){
                Theme.Form(form,400,250);form.Controls.Add(list);for(int index=0;index<80;index++)list.Items.Add("Тема "+index);form.Show();Application.DoEvents();
                Check((GetWindowLong(list.Handle,-16)&0x300000)==0,"topic list has no native scroll chrome");
                SendMessage(list.Handle,0x100,new IntPtr((int)Keys.End),IntPtr.Zero);Check(list.SelectedIndex==79,"topic list supports keyboard navigation to the last row");
                list.Items.Clear();Check(list.SelectedIndex==-1&&list.SelectedItem==null,"filter reset clears list selection safely");form.Close();
            }
            using(var form=new Form()){
                Theme.Form(form,640,420);
                var panel=Theme.Flow(true);
                var adapters=new AdapterList{Dock=DockStyle.None,Width=560};
                adapters.Items.Add(new AdapterRow(new[]{"net0","NAT","virtio-net-pci","52:54:00:11:22:33","10.0.2.0/24"}));
                adapters.Items.Add(new AdapterRow(new[]{"net1","MCAST","e1000e","52:54:00:11:22:44","239.192.1.1:20100"}));
                adapters.Items.Add(new AdapterRow(new[]{"net2","TAP","rtl8139","52:54:00:11:22:55","tap-stand0"}));
                adapters.Height=adapters.RowsHeight;
                panel.Controls.Add(adapters);
                var surface=new ScrollSurface(panel);
                form.Controls.Add(surface);form.Show();form.Activate();Application.DoEvents();
                int headerH=adapters.RowsHeight-3*adapters.ItemHeight;
                int y0=headerH+adapters.ItemHeight/2,y1=headerH+adapters.ItemHeight+adapters.ItemHeight/2;
                SendMessage(adapters.Handle,0x201,new IntPtr(1),new IntPtr((y0<<16)|40));
                SendMessage(adapters.Handle,0x202,IntPtr.Zero,new IntPtr((y0<<16)|40));
                Application.DoEvents();
                Check(adapters.SelectedIndex==0,"click selects first adapter row");
                var rects=new List<Rectangle>();
                InvalidateEventHandler track=(s,e)=>rects.Add(e.InvalidRect);
                adapters.Invalidated+=track;
                try{
                    SendMessage(adapters.Handle,0x201,new IntPtr(1),new IntPtr((y0<<16)|40));
                    SendMessage(adapters.Handle,0x202,IntPtr.Zero,new IntPtr((y0<<16)|40));
                    Check(adapters.SelectedIndex==0&&rects.Count==0,"re-clicking selected adapter row avoids redundant repaint");
                    SendMessage(adapters.Handle,0x200,IntPtr.Zero,new IntPtr((y1<<16)|40));
                    Check(rects.Count>0&&rects.All(r=>r.Top>=headerH&&r.Height<=adapters.ItemHeight),"hover invalidates only affected adapter rows");
                    rects.Clear();
                    SendMessage(adapters.Handle,0x201,new IntPtr(1),new IntPtr((y1<<16)|40));
                    SendMessage(adapters.Handle,0x202,IntPtr.Zero,new IntPtr((y1<<16)|40));
                    Check(adapters.SelectedIndex==1&&rects.Count>0&&rects.All(r=>r.Top>=headerH&&r.Height<=adapters.ItemHeight),"switching adapter row avoids full-table repaint");
                }finally{adapters.Invalidated-=track;}
                adapters.BeginUpdate();
                adapters.Items[1]=new AdapterRow(new[]{"net1","NAT","virtio-net-pci","52:54:00:11:22:44","10.0.3.0/24"});
                adapters.EndUpdate();
                Check(adapters.SelectedIndex==1&&!adapters.Scrollable,"in-place adapter update preserves selection and non-scrollable state");
                form.Close();
            }
            File.WriteAllText(args[0],J.Json().Serialize(J.O("passed",checks.Count,"checks",checks)));return 0;
        }catch(Exception error){File.WriteAllText(args[0],J.Json().Serialize(J.O("passed",checks.Count,"error",error.ToString())));return 1;}
    }
}

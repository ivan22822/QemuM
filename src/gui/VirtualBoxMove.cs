using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed partial class MainWindow {
    VBoxMoveDialog vboxMove;
    void OpenVBoxMove(){
        if(Backend==null)return;
        if(vboxMove!=null&&!vboxMove.IsDisposed){vboxMove.Activate();return;}
        vboxMove=new VBoxMoveDialog((command,args)=>Backend.CallAsync(command,args),VBoxMoved);
        vboxMove.Show(this);
    }
    void VBoxMoved(string name){
        CancelRead("library");
        Read("Обновляю библиотеку…",()=>Backend.Call("list"),result=>{
            if(standMode)libraryMode.Checked=false;
            search.Text="";
            Fill(result);
            SelectVm(name);
            footer.Text="Перенесена ВМ "+name+".";
            if(selected==name&&Row(name)!=null&&MessageBox.Show(this,
                "Запустить новую ВМ "+name+" с диска? Проверь драйвер диска, загрузку EFI и статический IP. LUKS открывай только внутри гостя. Возможна повторная активация Windows. Guest Additions удаляй только в копии после проверки входа.",
                "Перенос завершён",MessageBoxButtons.YesNo,MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2)==DialogResult.Yes)StartVm(name,quick:true);
        },error=>footer.Text="ВМ "+name+" создана. Не удалось обновить библиотеку: "+error.Message,"library");
    }
    internal void TrackMove(int delta){SnapshotJobs+=delta;}
}

sealed class VBoxMoveDialog : MotionDialog {
    readonly Func<string,object,Task<object>> call;
    readonly Action<string> restored;
    readonly FieldInput source=Theme.Input(),machine=Theme.Input(),target=Theme.Input();
    readonly FieldInput bios=Theme.Input();
    readonly ThemedSelector network=Theme.Combo("Выбери режим","NAT · новый MAC","Отключить сеть");
    readonly ThemedSelector standalone=Theme.Combo("BIOS · SATA","BIOS · IDE","EFI x64 · SATA");
    readonly CheckBox offline=new CheckBox{ForeColor=Theme.Text,BackColor=Theme.Bg,UseVisualStyleBackColor=false,Text="ВМ штатно выключена, сохранённого состояния нет",AutoSize=true};
    readonly CheckBox qga=new CheckBox{ForeColor=Theme.Text,BackColor=Theme.Bg,UseVisualStyleBackColor=false,Text="Добавить канал QEMU Guest Agent для новой ВМ",AutoSize=true};
    readonly CheckBox driver=new CheckBox{ForeColor=Theme.Text,BackColor=Theme.Bg,UseVisualStyleBackColor=false,Text="Проверены прошивка и драйвер загрузочного диска",AutoSize=true};
    internal readonly TransferFeedback feedback=new TransferFeedback();
    readonly ThemedEditor details=Theme.Editor();
    readonly Button preview,apply,cancel;
    readonly TableLayoutPanel fields=Theme.Fields();
    readonly ScrollSurface view;
    string operation;
    bool running,checking,requested;
    public VBoxMoveDialog(Func<string,object,Task<object>> rpc,Action<string> success){
        call=rpc;restored=success;Text="Перенести из VirtualBox";Theme.Form(this,980,840);
        Theme.Row(fields,"Выключенная ВМ",Theme.Browse(source,false,"VirtualBox|*.vbox;*.vdi;*.ovf;*.ova"),true);
        feedback.Name(fields,machine);
        Theme.Row(fields,"Новая папка дисков",Theme.Browse(target,false,"",PickFolder),true);
        Theme.Row(fields,"Сеть новой ВМ",network);
        Theme.Row(fields,"Только для одиночного VDI",standalone);
        Theme.Row(fields,"Единая прошивка OVMF для EFI x64",Theme.Browse(bios,false,"Прошивка QEMU|*.fd"),true);
        Theme.Row(fields,"",offline,true);
        Theme.Row(fields,"",driver,true);
        Theme.Row(fields,"",qga,true);
        foreach(var choice in new[]{network,standalone})choice.SelectedIndexChanged+=(s,e)=>InvalidatePreview();
        foreach(var check in new[]{driver,offline,qga})check.CheckedChanged+=(s,e)=>InvalidatePreview();
        feedback.AddSummary(fields);
        details.ReadOnly=true;details.Height=156;
        Theme.Row(fields,"Состав копии",details,true);
        feedback.Attach(fields);
        var buttons=Theme.Flow();
        preview=Theme.Button("Предпросмотр",async()=>await Preview());
        apply=Theme.Button("Перенести",async()=>await Restore(),true);
        cancel=Theme.Button("Отмена",async()=>await CancelJob());
        buttons.Controls.Add(preview);buttons.Controls.Add(apply);buttons.Controls.Add(cancel);
        foreach(var input in new[]{source,machine,target,bios})input.TextChanged+=(s,e)=>InvalidatePreview();
        InvalidatePreview();
        FormClosing+=(s,e)=>{if(running)e.Cancel=true;};
        view=new ScrollSurface(fields);
        feedback.Hint.SizeChanged+=(s,e)=>{if(!view.IsDisposed)view.PerformLayout();};
        Theme.AuxiliaryDialog(this,view,buttons,Text,
            "Выбери родительскую папку. Новая папка появится после проверки дисков.");
    }
    string PickFolder(){
        using(var picker=new FolderBrowserDialog()){
            picker.Description="Родительская папка дисков";picker.ShowNewFolderButton=false;
            if(picker.ShowDialog(this)!=DialogResult.OK)return null;
            return Path.Combine(picker.SelectedPath,machine.Text.Trim().Length==0?"vm-copy":machine.Text.Trim());
        }
    }
    void LockInputs(bool locked){
        // Native disabled checkboxes ignore ForeColor in dark mode.
        foreach(Control block in fields.Controls){
            if(block.Contains(feedback.Summary)||block.Contains(details)||block.Contains(feedback.Status))continue;
            var check=block.Controls.OfType<CheckBox>().FirstOrDefault();
            if(check==null)block.Enabled=!locked;
            else{
                check.AutoCheck=!locked;
                check.TabStop=!locked;
            }
        }
    }
    void ShowResult(){
        view.PerformLayout();
        view.ScrollOffset=view.ScrollBar.Maximum;
    }
    void InvalidatePreview(){
        operation=null;apply.Enabled=false;feedback.Clear();details.Text="Выбери .vbox, самостоятельный VDI или экспорт VirtualBox OVF/OVA. Для цепочки нужен исходный .vbox и VBoxManage.";
    }
    internal async Task Preview(){
        if(checking||running)return;
        InvalidatePreview();
        if(!feedback.Validate(machine)){view.PerformLayout();view.ScrollOffset=0;machine.Focus();return;}
        feedback.Message("Проверяю параметры…");checking=true;preview.Enabled=false;LockInputs(true);
        try{
            var plan=await call("vbox_transfer_preview",J.O("path",source.Text.Trim(),
                "target",target.Text.Trim(),"name",machine.Text.Trim(),"offline",offline.Checked,
                "driver",driver.Checked,"qga",qga.Checked,"bios",bios.Text.Trim(),"network",new[]{"","nat","off"}[network.SelectedIndex],
                "standalone",new[]{"bios-sata","bios-ide","efi-sata"}[standalone.SelectedIndex]));
            if(IsDisposed)return;
            feedback.Present(plan,machine.Text.Trim(),target.Text.Trim());
            details.Text=J.S(plan,"detail");operation=J.S(plan,"operation_id");
            apply.Enabled=operation.Length>0&&J.A(J.V(plan,"conflicts")).Length==0;
        }catch(Exception error){if(!IsDisposed)feedback.Message(error.Message);}
        finally{
            checking=false;
            if(!IsDisposed){
                preview.Enabled=true;LockInputs(false);
                ShowResult();
            }
        }
    }
    object Args(string action){return J.O("action",action,"name",machine.Text.Trim(),"operation_id",operation);}
    internal async Task CancelJob(){
        if(!running){Close();return;}
        if(!cancel.Enabled||requested)return;
        requested=true;cancel.Enabled=false;
        try{await call("vbox_transfer",Args("cancel"));}
        catch(Exception error){if(!IsDisposed){requested=false;feedback.Message(error.Message);}}
    }
    internal async Task Restore(){
        if(running||!apply.Enabled)return;
        if(!(System.Threading.SynchronizationContext.Current is WindowsFormsSynchronizationContext))
            System.Threading.SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        var main=Owner as MainWindow;
        running=true;requested=false;preview.Enabled=apply.Enabled=cancel.Enabled=false;
        LockInputs(true);
        ShowResult();
        if(main!=null)main.TrackMove(1);
        string completed=null;
        try{
            feedback.Message("Запуск проверки…");
            await call("vbox_transfer",Args("start"));
            for(;;){
                if(IsDisposed)return;
                var status=await call("vbox_transfer_status",Args("status"));
                if(IsDisposed)return;
                if(J.B(status,"done")){
                    if(J.S(status,"error").Length>0)throw new InvalidOperationException(J.S(status,"error"));
                    completed=J.S(J.V(status,"result"),"name");
                    if(completed!=machine.Text.Trim()){completed=null;throw new InvalidOperationException("Не подтверждено имя новой ВМ.");}
                    feedback.Message("Перенесена ВМ "+completed);break;
                }
                cancel.Enabled=!requested&&J.B(status,"can_cancel");
                bool follow=view.ScrollOffset==view.ScrollBar.Maximum;
                feedback.Update(status,requested);
                view.PerformLayout();
                if(follow)view.ScrollOffset=view.ScrollBar.Maximum;
                await Task.Delay(300);
            }
        }catch(Exception error){if(!IsDisposed){feedback.Message(error.Message);ShowResult();}}
        finally{
            if(main!=null)main.TrackMove(-1);
            running=false;operation=null;
            if(!IsDisposed){
                preview.Enabled=cancel.Enabled=true;
                LockInputs(false);
            }
        }
        if(completed!=null){if(!IsDisposed)Close();restored(completed);}
    }
}

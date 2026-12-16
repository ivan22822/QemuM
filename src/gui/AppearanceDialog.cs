using System;
using System.Drawing;
using System.Windows.Forms;

sealed class ThemePreview {
    ThemeMode saved=Theme.Mode;
    internal readonly ThemedSelector Choice=Theme.Combo("Светлая","Тёмная","Как в Windows");
    internal readonly Label Error=Theme.Label("",10,Theme.Red);
    internal ThemePreview(MotionDialog owner){
        Error.Visible=false;
        Choice.SelectedIndex=(int)saved;
        Choice.AccessibleName="Тема приложения";
        Choice.SelectedIndexChanged+=(s,e)=>{
            if(Choice.SelectedIndex<0||owner.ClosingWithMotion)return;
            Error.Visible=false;
            Theme.SetMode((ThemeMode)Choice.SelectedIndex);
        };
    }
    internal bool Save(){
        try {Theme.Save();}
        catch(Exception ex){
            if(!(ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException))throw;
            Error.Text="Не удалось сохранить тему. "+ex.Message;
            Error.Visible=true;
            return false;
        }
        saved=Theme.Mode;
        return true;
    }
    internal void Restore(){
        if(Theme.Mode!=saved)Theme.SetMode(saved);
        Choice.SelectedIndex=(int)saved;
        Error.Visible=false;
    }
}

sealed class AppearanceDialog : MotionDialog {
    readonly ThemePreview preview;
    bool finished;

    public AppearanceDialog() {
        Text="Настройки приложения";
        Theme.Form(this,720,450);
        MinimumSize=new Size(540,440);
        var body=Theme.Fields();
        preview=new ThemePreview(this);
        var choice=preview.Choice;
        var error=preview.Error;
        Theme.Row(body,"Тема приложения",choice,true);
        var message=Theme.Label(Theme.HighContrast
            ?"Сейчас действуют контрастные цвета Windows. Выбранная тема будет видна после отключения высокой контрастности."
            :"Тема меняется сразу во всех окнах. Нажми «Применить», чтобы сохранить выбор.",10,Theme.Muted);
        Theme.Row(body,"",message,true);
        var example=Theme.Input("Моя виртуальная машина");
        example.AccessibleDescription="Это пример. Введённый текст не сохраняется.";
        Theme.Row(body,"Пример поля ввода",example,true);
        error.Visible=false;
        Theme.Row(body,"",error,true);
        var actions=Theme.Flow();
        var apply=Theme.Button("Применить",Apply,true);
        var cancel=Theme.Button("Отмена",()=>{ DialogResult=DialogResult.Cancel; Close(); });
        actions.Controls.Add(cancel);actions.Controls.Add(apply);
        AcceptButton=apply;CancelButton=cancel;
        Theme.AuxiliaryDialog(this,body,actions,Text,"Оформление","СЕРВИС");
        Shown+=(s,e)=>choice.Focus();
    }
    void Apply() {
        if(ClosingWithMotion||finished)return;
        if(!preview.Save())return;
        DialogResult=DialogResult.OK;
        Close();
    }
    void EndPreview() {
        if(finished)return;
        finished=true;
        preview.Restore();
    }
    protected override void OnFormClosed(FormClosedEventArgs args) {EndPreview();base.OnFormClosed(args);}
    protected override void Dispose(bool disposing) {if(disposing)EndPreview();base.Dispose(disposing);}
}

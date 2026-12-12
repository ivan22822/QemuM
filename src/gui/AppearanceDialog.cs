using System;
using System.Drawing;
using System.Windows.Forms;

// A preview is scoped to this dialog. No data is attached to VM profiles.
sealed class AppearanceDialog : MotionDialog {
    readonly ThemeMode original=Theme.Mode;
    readonly ThemedSelector choice=Theme.Combo("Светлая","Тёмная","Как в Windows");
    readonly Label error=Theme.Label("",10,Theme.Red);
    bool committed,finished;

    public AppearanceDialog() {
        Text="Настройки приложения";
        Theme.Form(this,720,550);
        MinimumSize=new Size(540,440);
        var body=Theme.Fields();
        choice.SelectedIndex=(int)original;
        choice.AccessibleName="Тема приложения";
        choice.SelectedIndexChanged+=(s,e)=>{
            if(choice.SelectedIndex<0||ClosingWithMotion)return;
            error.Visible=false;
            Theme.SetMode((ThemeMode)choice.SelectedIndex);
        };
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
        try {Theme.Save();}
        catch(Exception ex) {
            if(!(ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException))throw;
            error.Text="Не удалось сохранить тему. "+ex.Message;
            error.Visible=true;
            return;
        }
        committed=true;
        DialogResult=DialogResult.OK;
        Close();
    }
    void EndPreview() {
        if(finished)return;
        finished=true;
        if(!committed && Theme.Mode!=original)Theme.SetMode(original);
    }
    protected override void OnFormClosed(FormClosedEventArgs args) {EndPreview();base.OnFormClosed(args);}
    protected override void Dispose(bool disposing) {if(disposing)EndPreview();base.Dispose(disposing);}
}

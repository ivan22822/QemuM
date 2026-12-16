using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Views depend on this contract, not on future RPC command names or disk operations.
interface ISnapshotUiService {
    bool Supports(string feature);
    Task<object> Load();
    Task<object> Execute(SnapshotUiRequest request);
    event Action<SnapshotUiProgress> Progress;
}
sealed class SnapshotUiRequest {
    public readonly string Action;public readonly object Snapshot;public readonly Dictionary<string,object> Options;
    public SnapshotUiRequest(string action,object snapshot=null,Dictionary<string,object> options=null){Action=action;Snapshot=snapshot;Options=options??J.O();}
}
sealed class SnapshotUiProgress {
    public string OperationId {get;set;}public string Phase {get;set;}public long? Done {get;set;}public long? Total {get;set;}public bool CanCancel {get;set;}
}
interface ISnapshotReadLifetime {void CancelLoad();}
sealed class LegacySnapshotUiService : ISnapshotUiService,ISnapshotReadLifetime {
    readonly MainWindow main;readonly string name;
    string[] capabilities=new string[0];
    int revision;
    CancellationTokenSource loadCancellation=new CancellationTokenSource();
    public LegacySnapshotUiService(MainWindow main,string name){this.main=main;this.name=name;}
    public event Action<SnapshotUiProgress> Progress;
    public bool Supports(string feature){return new[]{"create_live","restore_start","refresh"}.Contains(feature)||capabilities.Contains(feature);}
    Task<object> Call(string message,string command,Dictionary<string,object> args){
        if(command=="snapshots"&&main.Backend!=null){if(loadCancellation==null)loadCancellation=new CancellationTokenSource();return main.Backend.CallAsync(command,args,false,loadCancellation.Token);}
        var completion=new TaskCompletionSource<object>();
        if(main.Backend==null||main.Busy){completion.SetException(new InvalidOperationException(main.Busy?"Дождись завершения текущей операции.":"Служба менеджера не подключена."));return completion.Task;}
        main.Run(message,()=>main.Backend.Call(command,args),result=>completion.SetResult(result),error=>completion.SetException(error),false);
        return completion.Task;
    }
    async Task<object> RunPlan(object plan){
        main.SnapshotJobs++;
        try{return await WaitPlan(plan);}
        finally{main.SnapshotJobs--;}
    }
    async Task<object> WaitPlan(object plan){
        string id=J.S(plan,"operation_id");
        await Call("Запускаю подтверждённый план…","snapshot_job_start",J.O("name",name,"operation_id",id));
        for(;;){
            var status=await Call("Операция снимков выполняется…","snapshot_job_status",J.O("name",name,"operation_id",id));
            var handler=Progress;
            if(handler!=null)handler(new SnapshotUiProgress{OperationId=id,Phase=J.S(status,"phase"),CanCancel=J.B(status,"can_cancel"),Done=J.V(status,"completed")==null?(long?)null:J.L(status,"completed"),Total=J.V(status,"total")==null?(long?)null:J.L(status,"total")});
            if(J.B(status,"done")){
                string error=J.S(status,"error");
                if(error.Length>0){if(J.S(J.V(status,"failure"),"code")=="CANCELLED")throw new OperationCanceledException(error);throw new InvalidOperationException(J.S(J.V(status,"failure"),"code")+": "+error+"\r\nID: "+id+"\r\n"+(J.B(status,"disks_changed")?"Запись дисков уже начиналась; проверь журнал.":"Замена исходных образов не начиналась.")+(J.B(status,"start_allowed")?" Операция завершена; перед запуском обнови каталог.":" Запуск заблокирован до сверки."));}
                return J.V(status,"result");
            }
            await Task.Delay(300);
        }
    }
    public async Task<object> Load(){
        var result=await Call("Читаю снимки дисков…","snapshots",J.O("name",name));
        capabilities=J.A(J.V(result,"capabilities")).Select(Convert.ToString).ToArray();
        revision=J.N(result,"revision");
        var catalog=new Dictionary<string,object>(J.D(result));catalog["context"]=J.V(main.Row(name),"data");
        string state=main.State(name);catalog["vm_state"]=J.B(result,"online")?(new[]{"paused","prelaunch","shutdown"}.Contains(state)?state:"running"):"stopped";
        main.RememberSnapshots(name,catalog);return catalog;
    }
    public void CancelLoad(){if(loadCancellation!=null){loadCancellation.Cancel();loadCancellation.Dispose();loadCancellation=null;}}
    public async Task<object> Execute(SnapshotUiRequest request){
        if(request.Action=="create"){
            var plan=await Call("Проверяю план снимка…","snapshot_plan",J.O("name",name,"options",request.Options));
            string disks=String.Join("\r\n",J.A(J.V(plan,"disks")).Select(row=>J.S(row,"path")));
            string excluded=String.Join("\r\n",J.A(J.V(plan,"excluded")).Select(row=>J.S(row,"path",J.S(row,"device"))+" · "+J.S(row,"reason")));
            using(var confirmation=new SnapshotPlanDialog("Будут сохранены диски:\r\n"+disks+(excluded.Length>0?"\r\n\r\nНе включаются:\r\n"+excluded:"")+"\r\n\r\n"+J.S(plan,"detail"))){if(confirmation.ShowDialog(main)!=DialogResult.OK)throw new OperationCanceledException("Создание отменено до записи в диски.");}
            return await RunPlan(plan);
        }
        if(request.Action=="cancel")return await Call("Запрашиваю безопасную отмену…","snapshot_cancel",J.O("name",name,"operation_id",J.S(request.Options,"operation_id")));
        if(request.Action=="export"){
            var plan=await Call("Проверяю независимую копию…","snapshot_export_plan",J.O("name",name,"group_id",J.S(request.Snapshot,"id"),"options",request.Options));
            using(var confirmation=new SnapshotPlanDialog(J.S(plan,"detail")+"\r\nКонсервативный резерв места: "+J.L(plan,"required_bytes")+" байт.\r\nИсходные образы не изменяются.")){if(confirmation.ShowDialog(main)!=DialogResult.OK)throw new OperationCanceledException();}
            return await RunPlan(plan);
        }
        if(request.Action=="recover")return await Call("Сверяю результат незавершённой операции…","snapshot_recover",J.O("name",name,"operation_id",J.S(request.Options,"operation_id")));
        if(request.Action=="schedule")return await Call("Сохраняю расписание…","snapshot_schedule",J.O("name",name,"revision",revision,"options",request.Options));
        if(request.Action=="edit"||request.Action=="protect")return await Call("Сохраняю метаданные снимка…","snapshot_metadata",J.O("name",name,"group_id",J.S(request.Snapshot,"id"),"revision",revision,"action",request.Action,"options",request.Options));
        if(request.Action=="adopt")return await Call("Проверяю старый снимок…","snapshot_adopt",J.O("name",name,"tag",J.S(request.Snapshot,"name"),"confirm",J.S(request.Options,"confirm")));
        if(request.Action=="restore_start"||request.Action=="restore"||request.Action=="delete"){
            if(J.S(request.Snapshot,"kind")=="ram"&&request.Action!="delete"){
                using(var confirmation=new SnapshotPlanDialog("Будут восстановлены RAM, CPU, устройства и все диски выбранной группы.\r\nПеред загрузкой создаётся страховочное полное состояние.\r\nЕсли VM выключена, QEMU запустится на паузе; гостевой код до проверки не выполняется.\r\nБез продолжения VM останется на паузе.")){if(confirmation.ShowDialog(main)!=DialogResult.OK)throw new OperationCanceledException("Возобновление отменено.");}
                var full=await Call("Восстанавливаю полное состояние…","snapshot_ram_restore",J.O("name",name,"group_id",J.S(request.Snapshot,"id"),"start_after",request.Action=="restore_start"));main.OpenPanel(name);return full;
            }
            if(!new[]{"disk","external"}.Contains(J.S(request.Snapshot,"kind","disk"))&&!(request.Action=="delete"&&J.S(request.Snapshot,"kind")=="ram"))throw new InvalidOperationException("Для этого типа нужен отдельный режим восстановления.");
            var plan=await Call("Проверяю выбранную группу…","snapshot_operation_plan",J.O("name",name,"action",request.Action=="delete"?"offline-delete":"offline-restore","group_id",J.S(request.Snapshot,"id"),"options",request.Options));
            string disks=String.Join("\r\n",J.A(J.V(plan,"disks")).Select(row=>J.S(row,"path")));
            string changes=String.Join("\r\n",J.A(J.V(plan,"config_diff")).Select(row=>J.S(row,"field")+": "+J.Json().Serialize(J.V(row,"current"))+" → "+J.Json().Serialize(J.V(row,"saved"))));
            using(var confirmation=new SnapshotPlanDialog("Изменяемые диски:\r\n"+disks+"\r\n\r\n"+J.S(plan,"detail")+(changes.Length>0?"\r\n\r\nИзменения параметров:\r\n"+changes:""))){if(confirmation.ShowDialog(main)!=DialogResult.OK)throw new OperationCanceledException("Действие отменено до записи.");}
            var result=await RunPlan(plan);
            if(request.Action=="restore_start"){
                try{await Call("Диски восстановлены. Запускаю VM…","start",J.O("name",name,"boot","disk"));main.OpenPanel(name);}
                catch(Exception error){throw new InvalidOperationException("Диски восстановлены. Следующий запуск не удался: "+error.Message+" Повторный откат не выполнялся.",error);}
            }
            return result;
        }
        throw new InvalidOperationException("Эта операция ещё не подключена к службе снимков.");
    }
}
sealed class SnapshotPlanDialog : MotionDialog {
    public SnapshotPlanDialog(string text){
        Text="План снимка";Theme.Form(this,820,640);var content=new Panel{Dock=DockStyle.Fill,Padding=Theme.ContentInset};
        var details=Theme.Editor(text);details.ReadOnly=true;content.Controls.Add(details);var buttons=Theme.Flow();
        var accept=Theme.Button("Подтвердить действие",()=>{DialogResult=DialogResult.OK;Close();},true);var cancel=Theme.Button("Отмена",Close);
        buttons.Controls.Add(accept);buttons.Controls.Add(cancel);AcceptButton=accept;CancelButton=cancel;
        Theme.AuxiliaryDialog(this,content,buttons,"Проверка перед изменением","Состав дисков подтверждён службой · план действует две минуты");Shown+=(sender,args)=>details.Input.Select(0,0);
    }
}
sealed class SnapshotUiEntry {
    public readonly object Raw;public readonly string Id,Name,Description,Kind,State;public readonly DateTime? Date;
    public SnapshotUiEntry(object raw){
        Raw=raw;Id=J.S(raw,"id",J.S(raw,"name"));Name=J.S(raw,"label",J.S(raw,"name","Без названия"));Description=J.S(raw,"description");Kind=J.S(raw,"kind","disk");State=J.S(raw,"state","ready");
        long seconds=J.L(raw,"date");if(seconds>0)try{Date=new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc).AddSeconds(seconds).ToLocalTime();}catch(ArgumentOutOfRangeException){}
    }
    public string TypeText {get{return Kind=="ram"?"Диски + RAM":Kind=="external"?"Внешний снимок":"Снимок дисков";}}
    public string StateText {get{return State=="ready"?"Доступен":State=="partial"?"Неполная группа":State=="missing"?"Диск недоступен":State=="incompatible"?"Несовместим":State=="uncertain"?"Результат не подтверждён":State=="recovery-required"?"Нужно восстановление":"Состояние: "+State;}}
    public string DateText {get{return Date.HasValue?Date.Value.ToString("dd.MM.yyyy · HH:mm"):"Дата не передана";}}
    public bool Protected {get{return J.D(Raw).ContainsKey("protected")?J.B(Raw,"protected"):J.B(Raw,"checkpoint")||J.S(Raw,"name").StartsWith("before-restore-",StringComparison.Ordinal);}}
    public override string ToString(){return Name;}
}
sealed class SnapshotDetailsCard : BufferedPanel {
    SnapshotUiEntry entry;
    const TextFormatFlags wrap=TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding;
    public SnapshotDetailsCard(){Dock=DockStyle.Fill;BackColor=Theme.Bg;SetStyle(ControlStyles.ResizeRedraw,true);}
    int Px(float value){return (int)Math.Ceiling(value*DeviceDpi/96F);}
    int Measure(string text,int width,float pixels,int weight){if(String.IsNullOrWhiteSpace(text))return 0;using(var font=UiTypography.Gdi(pixels*DeviceDpi/96F,weight))return TextRenderer.MeasureText(text,font,new Size(Math.Max(1,width),Int32.MaxValue),wrap).Height;}
    int TitleHeight(int width){return entry==null?0:Math.Min(Px(96),Measure(entry.Name,width,15,600));}
    public override Size GetPreferredSize(Size proposedSize){
        int width=Math.Max(1,proposedSize.Width-2*Px(10));int description=entry==null?0:Measure(entry.Description,width,11,400);
        return new Size(Math.Max(1,proposedSize.Width),Px(10+18+8+12+4*32+10)+TitleHeight(width)+(description>0?Px(12)+description:0));
    }
    public void ShowEntry(SnapshotUiEntry value){bool selectionChanged=entry==null||value==null||entry.Id!=value.Id;entry=value;AccessibleName=value==null?Text:SnapshotUiText.Details(value,null);
        for(Control parent=Parent;parent!=null;parent=parent.Parent){var scroll=parent as ScrollSurface;if(scroll!=null){scroll.PerformLayout();if(selectionChanged)scroll.ScrollOffset=0;break;}}Invalidate();}
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);if(Width<2||Height<2)return;var g=e.Graphics;g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        if(entry==null)return;
        float dpi=DeviceDpi/96F;int pad=Px(10),width=Math.Max(1,Width-2*pad),top=pad;
        using(var font=UiTypography.Gdi(10*dpi,500))TextRenderer.DrawText(g,"СНИМОК",font,new Rectangle(pad,top,width,Px(18)),Theme.Muted,TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.VerticalCenter);
        top+=Px(18+8);int titleHeight=TitleHeight(width);
        using(var font=UiTypography.Gdi(15*dpi,600))TextRenderer.DrawText(g,entry.Name,font,new Rectangle(pad,top,width,titleHeight),Theme.Text,wrap|TextFormatFlags.EndEllipsis);
        top+=titleHeight+Px(12);
        string[] labels={"Тип","Создан","Размер","Защита"};string[] values={entry.Kind=="ram"?"Полное состояние":entry.Kind=="external"?"Внешний снимок":"Снимок дисков",entry.Date.HasValue?entry.Date.Value.ToString("dd.MM.yyyy · HH:mm"):"Нет данных",J.S(entry.Raw,"size","Нет данных"),entry.Protected?"Включена":"Выключена"};
        using(var font=UiTypography.Gdi(11*dpi,400))using(var pen=new Pen(Theme.Line)){for(int i=0;i<labels.Length;i++){
            int rowHeight=Px(32),labelWidth=Px(64);var flags=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g,labels[i],font,new Rectangle(pad,top,labelWidth,rowHeight),Theme.Muted,flags);
            TextRenderer.DrawText(g,values[i],font,new Rectangle(pad+labelWidth+Px(8),top,Math.Max(1,width-labelWidth-Px(8)),rowHeight),Theme.Text,flags|TextFormatFlags.Right);
            if(i<labels.Length-1)g.DrawLine(pen,pad,top+rowHeight,Width-pad,top+rowHeight);top+=rowHeight;
        }}
        if(!String.IsNullOrWhiteSpace(entry.Description))using(var font=UiTypography.Gdi(11*dpi,400))TextRenderer.DrawText(g,entry.Description,font,new Rectangle(pad,top+Px(12),width,Math.Max(1,Height-top-Px(12)-pad)),Theme.Muted,wrap|TextFormatFlags.EndEllipsis);
    }
}

sealed class SnapshotUiList : ThemedList {
    public SnapshotUiList(){ItemHeight=68;AccessibleName="Список снимков";}
    protected override string RowHint(int index){
        var item=(SnapshotUiEntry)Items[index];
        return item.Name+"\r\n"+item.TypeText+" · "+item.StateText+(item.Protected?" · Защищён":"")+"\r\n"+item.DateText;
    }
    protected override void DrawItem(Graphics graphics,int index,Rectangle bounds,bool active){
        var item=(SnapshotUiEntry)Items[index];float scale=RowScale;
        int pad=(int)(14*scale),mid=bounds.Top+bounds.Height/2;
        bool compact=bounds.Width<300*scale;
        Color ink=!Enabled?Theme.Disabled:active?Theme.OnSelected:Theme.Text;
        Color secondary=!Enabled?Theme.Disabled:active&&SystemInformation.HighContrast?Theme.OnSelected:Theme.Muted;
        DrawSelection(graphics,index,bounds,active);
        graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        if(!compact)ReferenceIcons.Draw(graphics,item.Kind=="ram"?"dialog:monitor":"dialog:layers",new RectangleF(bounds.Left+pad,mid-9*scale,18*scale,18*scale),active?ink:secondary);
        int left=bounds.Left+(compact?pad:(int)(44*scale)),right=bounds.Right-pad;
        const TextFormatFlags flags=TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.PreserveGraphicsClipping;
        if(!compact||item.Protected){
            string tag=item.Protected?"ЗАЩИТА":item.Kind=="ram"?"RAM":item.Kind=="external"?"СЛОЙ":"ДИСК";
            using(var font=UiTypography.Gdi(10*scale,500)){
                int width=(int)Math.Ceiling(70*scale);
                if(right-left-width>80*scale){
                    TextRenderer.DrawText(graphics,tag,font,new Rectangle(right-width,mid-(int)(20*scale),width,(int)(22*scale)),secondary,(flags&~TextFormatFlags.EndEllipsis)|TextFormatFlags.Right);
                    right-=width+pad;
                }
            }
        }
        using(var font=UiTypography.Gdi(13*scale,500))TextRenderer.DrawText(graphics,item.Name,font,new Rectangle(left,mid-(int)(20*scale),Math.Max(1,right-left),(int)(22*scale)),ink,flags);
        string detail=item.Date.HasValue?item.Date.Value.ToString("dd MMM yyyy · HH:mm",System.Globalization.CultureInfo.GetCultureInfo("ru-RU")):"Нет данных";
        if(item.State!="ready"){
            detail=item.StateText+" · "+detail;
            if(Enabled&&!SystemInformation.HighContrast)secondary=item.State=="missing"?Theme.Red:Theme.Yellow;
        }
        using(var font=UiTypography.Gdi(11*scale))TextRenderer.DrawText(graphics,detail,font,new Rectangle(left,mid+(int)(2*scale),Math.Max(1,bounds.Right-pad-left),(int)(20*scale)),secondary,flags);
    }
}

// Future capabilities unlock the existing forms; unsupported requests never reach Execute.
sealed class SnapshotOperationDialog : MotionDialog {
    readonly ISnapshotUiService service;readonly string action;readonly SnapshotUiEntry entry;readonly object catalog;
    readonly Dictionary<string,Control> fields=new Dictionary<string,Control>();readonly Label reason=Theme.Label("",10,Theme.Yellow);
    readonly Button apply;readonly FlowLayoutPanel buttons=Theme.Flow();readonly TableLayoutPanel form=Theme.Fields();
    public SnapshotUiRequest Request {get;private set;}
    public SnapshotOperationDialog(ISnapshotUiService service,string action,SnapshotUiEntry entry,object catalog){
        this.service=service;this.action=action;this.entry=entry;this.catalog=catalog;
        string title=Title(action);Text=title;Theme.Form(this,700,760);
        Build();Theme.Row(form,"",reason,true);apply=Theme.Button(ApplyText(action),Accept,action!="delete",action=="delete");apply.Enabled=false;
        var dismiss=Theme.Button("Отмена",Close);buttons.Controls.Add(dismiss);buttons.Controls.Add(apply);AcceptButton=apply;CancelButton=dismiss;
        if(action!="create")Theme.AuxiliaryDialog(this,form,buttons,title,entry==null?"Настройки операции":entry.Name,"ОПЕРАЦИЯ СО СНИМКАМИ");else Theme.Dialog(this,form,buttons,title,action=="create"?J.S(J.V(catalog,"context"),"label",J.S(catalog,"name","")):entry==null?"Настройки операции · изменения выполняются только после подтверждения":entry.Name,action=="create"?"СОЗДАНИЕ СНИМКА":"");
        foreach(Control control in fields.Values){control.TextChanged+=(sender,args)=>ValidateRequest();var check=control as CheckBox;if(check!=null)check.CheckedChanged+=(sender,args)=>ValidateRequest();var selector=control as ThemedSelector;if(selector!=null)selector.SelectedIndexChanged+=(sender,args)=>ValidateRequest();}
        Shown+=(sender,args)=>{var first=fields.Values.FirstOrDefault(control=>control.Enabled);if(first!=null)first.Focus();};
        ValidateRequest();
    }
    static string Title(string value){switch(value){case "adopt":return "Принятие старого снимка";case "create":return "Новый снимок";case "edit":return "Название и описание";case "restore":return "Восстановление снимка";case "delete":return "Удаление снимка";case "export":return "Независимая резервная копия";case "schedule":return "Расписание и хранение";case "recover":return "Незавершённая операция";default:return "Защита снимка";}}
    static string ApplyText(string value){return value=="create"?"Создать снимок":value=="delete"?"Удалить снимок":value=="restore"?"Подтвердить восстановление":value=="export"?"Создать копию":value=="recover"?"Начать восстановление":"Сохранить";}
    FieldInput Input(string key,string title,string text="",bool full=true){var control=Theme.Input(text);fields[key]=control;Theme.Row(form,title,control,full);return control;}
    ThemedSelector Select(string key,string title,params string[] values){var control=Theme.Combo(values);fields[key]=control;Theme.Row(form,title,control,true);return control;}
    CheckBox Check(string key,string text,bool value=false){var control=new CheckBox{Text=text,Checked=value,AutoSize=true,ForeColor=Theme.Text};fields[key]=control;Theme.Row(form,"",control,true);return control;}
    void Note(string value){Theme.Row(form,"",Theme.Label(value,10,Theme.Muted),true);}
    void TextView(string value,int height=145){var control=Theme.Editor(value);control.Height=height;control.ReadOnly=true;Theme.Row(form,"",control,true);Shown+=(sender,args)=>control.Input.Select(0,0);}
    void Build(){
        string feature=action=="edit"?"metadata":action;
        if(action!="create"&&action!="restore"&&!service.Supports(feature))Note("Эта возможность появится после обновления службы снимков. Пока можно посмотреть настройки; сохранение отключено.");
        if(action=="create"||action=="edit"){
            var title=Input("label","Название снимка",action=="edit"&&entry!=null?entry.Name:"",action!="create");title.Placeholder="Имя по умолчанию";
            if(action=="create"){var kind=Theme.Combo("Снимок дисков","Полное состояние / RAM","Внешний слой диска");kind.SelectedIndex=J.S(catalog,"default_snapshot_kind")=="external"?2:0;fields["kind"]=kind;Theme.Row(form,"Тип снимка",kind);}
            var description=Theme.Editor(action=="edit"&&entry!=null?entry.Description:"");description.Height=72;fields["description"]=description;Theme.Row(form,"Описание",description,true);
            if(action=="create"){
                var protection=Theme.Button("Защитить от удаления",()=>{});protection.Enabled=false;protection.AccessibleDescription="Защиту можно включить у готового снимка. Защита при создании пока не поддерживается службой.";var protectionRow=Theme.Flow();protectionRow.Controls.Add(protection);Theme.Row(form,"Защита",protectionRow,true);Note(protection.AccessibleDescription);
                var context=J.V(catalog,"context");var details=new ReferenceDataCard();details.Present(new[]{"Состояние машины","Диск","Свободное место"},new[]{Theme.State(J.S(catalog,"vm_state","checking")),J.S(context,"disk_path","Нет данных"),J.S(catalog,"available_space","Нет данных")});Theme.Row(form,"",details,true);
                Check("include_config","Сохранить параметры VM вместе со снимком");
                Select("consistency","Подготовка гостя","Без подготовки гостевой файловой системы","Подготовить через QEMU Guest Agent");
                Note("Снимок дисков не сохраняет открытые программы. Внутренний снимок находится в образе и не заменяет независимую резервную копию.\r\nRAM может содержать пароли и другие личные данные. Её место хранения и необходимое свободное место проверяются службой перед записью.");
            }
        }else if(action=="adopt"){
            TextView(SnapshotUiText.Details(entry,catalog),230);
            Note("Принятие привяжет один старый снимок к проверенному диску и выдаст UUID. Содержимое диска не меняется. Сначала выключи VM. Старые многодисковые группы автоматически не принимаются.");
            Input("confirm","Введи внутренний тег снимка");
        }else if(action=="restore"){
            TextView(SnapshotUiText.Details(entry,catalog),165);
            Select("restore_scope","Что восстановить","Только диски","Диски и параметры VM");
            Check("start_after","Запустить VM после восстановления",true);
            Note("Текущие данные дисков будут заменены выбранной точкой. Перед откатом служба должна создать страховочный снимок.\r\nБез RAM гостевая ОС загрузится заново. Неизвестные и неполные группы восстанавливать нельзя.");
            Note("Офлайн-операции резервируют оригиналы на всё время подготовки и публикации. Прежние образы сохраняются для восстановления. Требуется место для полных рабочих копий; VM останется выключенной, если запуск не выбран.");
            Input("confirm","Для подтверждения введи название снимка");
        }else if(action=="delete"){
            TextView(SnapshotUiText.Details(entry,catalog),180);
            Note("Удаляется выбранная точка восстановления, а не сама VM. Точное освобождение места заранее не гарантируется: блоки могут использоваться другими снимками.\r\nЗащищённые и страховочные точки требуют отдельного снятия защиты.");
        }else if(action=="export"){
            var scope=Select("export_scope","Источник копии","Выбранный снимок","Текущее состояние дисков");if(entry==null){scope.SelectedIndex=1;scope.Enabled=false;}
            var path=Theme.Input();fields["path"]=path;Theme.Row(form,"Новый ZIP · независимые образы и manifest",Theme.Browse(path,true,"Независимая копия ZIP|*.zip"),true);
            Select("format","Формат копии","qcow2","raw");Check("include_config","Добавить параметры VM",true);Check("verify","Проверить результат экспорта",true);
            Note("Независимая копия создаётся отдельно от внутренних снимков. Наличие и размер результата должна подтвердить служба снимков; выбор пути ничего не записывает. RAM в обычную копию не включается.");
        }else if(action=="schedule"){
            var schedule=J.V(catalog,"schedule");Check("enabled","Включить автоматические снимки",J.B(schedule,"enabled"));
            var frequency=Select("frequency","Периодичность","Каждый день","Раз в неделю","Через заданный интервал");frequency.SelectedIndex=Math.Max(0,Array.IndexOf(new[]{"daily","weekly","interval"},J.S(schedule,"frequency","daily")));Input("time","Время запуска · ЧЧ:ММ",J.S(schedule,"time","03:00"));
            var weekday=Select("weekday","День недели · для еженедельного запуска","Понедельник","Вторник","Среда","Четверг","Пятница","Суббота","Воскресенье");weekday.SelectedIndex=Math.Max(0,Array.IndexOf(new[]{"mon","tue","wed","thu","fri","sat","sun"},J.S(schedule,"weekday","mon")));
            fields["interval"]=Theme.Number(J.N(schedule,"interval_days",1),1,365);Theme.Row(form,"Интервал, дней",fields["interval"]);
            fields["keep_count"]=Theme.Number(J.N(schedule,"keep_count",10),1,10000);Theme.Row(form,"Хранить автоматических незащищённых точек",fields["keep_count"]);
            fields["keep_days"]=Theme.Number(J.N(schedule,"keep_days",30),1,3650);Theme.Row(form,"Срок хранения автоматических точек, дней",fields["keep_days"]);
            var offline=Select("when_offline","Если VM выключена","Пропустить запуск","Создать офлайн, если поддерживается");offline.SelectedIndex=J.S(schedule,"when_offline")=="create"?1:0;
            var protect=Check("preserve_protected","Закреплённые и аварийные страховочные точки не удаляются",true);protect.Enabled=false;
            Note("Режим работы расписания: "+J.S(schedule,"runtime_description","служба ещё не передала сведения о фоновом выполнении")+". Пропущенные запуски не должны накапливаться в очередь. Причины пропуска отображаются в истории.");
        }else if(action=="recover"){
            TextView(SnapshotUiText.Operations(catalog),230);Input("operation_id","ID операции для восстановления");
            Note("До подтверждения согласованного состояния дисков запуск VM должен оставаться заблокированным. Эта форма не выполняет слепой повтор предыдущей операции.");
        }else{
            Check("protected","Защитить снимок от удаления и автоматической очистки",entry!=null&&entry.Protected);
            Note("Снятие защиты не должно разрешать удаление точки, которая нужна незавершённому восстановлению.");
        }
    }
    string TextOf(string key){return fields.ContainsKey(key)?fields[key].Text.Trim():"";}
    bool Checked(string key){return fields.ContainsKey(key)&&((CheckBox)fields[key]).Checked;}
    int Index(string key){return ((ThemedSelector)fields[key]).SelectedIndex;}
    string Disabled(string feature,string description){return service.Supports(feature)?null:description+" — пока не поддерживается службой снимков.";}
    internal string ValidateOptions(){
        if(TextOf("label").Length>120||TextOf("description").Length>4000)return "Название — до 120 символов, описание — до 4000.";
        if(TextOf("label").Any(Char.IsControl))return "Название должно быть одной строкой без управляющих символов.";
        bool online=J.B(catalog,"online");
        if(action=="create"){
            if(!online&&!SnapshotUiText.IsStopped(catalog))return "Состояние VM не подтверждено. Сначала обнови список.";
            if(J.B(catalog,"recovery_required"))return "Сначала нужно завершить восстановление предыдущей операции.";
            string missing=Disabled(online?"create_live":"create_offline",online?"Создание снимка":"Создание при выключенной VM");if(missing!=null)return missing;
            if(Index("kind")==1&&(missing=Disabled("ram","Полное состояние с RAM"))!=null)return missing;
            if(Index("kind")==2&&(missing=Disabled("external","Внешние снимки"))!=null)return missing;
            if((TextOf("label").Length>0||TextOf("description").Length>0)&&!service.Supports("metadata_on_create")&&(missing=Disabled("metadata","Сохранение названия и описания"))!=null)return missing;
            if(Checked("include_config")&&(missing=Disabled("config","Сохранение параметров VM"))!=null)return missing;
            if(Index("consistency")==1&&(missing=Disabled("guest_freeze","Подготовка через Guest Agent"))!=null)return missing;
        }else if(action=="adopt"){
            if(!SnapshotUiText.IsStopped(catalog)||J.B(catalog,"recovery_required"))return "Сначала выключи VM и заверши проверку незавершённых операций.";
            if(entry==null||!entry.Id.StartsWith("legacy-",StringComparison.Ordinal))return "Выбери старый снимок без метаданных QemuM.";
            if(TextOf("confirm")!=J.S(entry.Raw,"name"))return "Введи точный внутренний тег снимка.";
            return Disabled("adopt","Принятие старых снимков");
        }else if(action=="restore"){
            if(online&&(entry==null||entry.Kind!="ram"))return "Для восстановления дисков сначала штатно выключи VM.";
            if(!SnapshotUiText.IsStopped(catalog)&&!(online&&entry!=null&&entry.Kind=="ram"&&new[]{"paused","prelaunch"}.Contains(J.S(catalog,"vm_state"))))return "Сначала выключи VM либо поставь её на паузу для полного состояния.";
            if(entry==null||entry.State!="ready"||J.B(catalog,"recovery_required"))return "Восстановление заблокировано: группа не подтверждена или нужна проверка предыдущей операции.";
            if(TextOf("confirm")!=entry.Name)return "Введи точное название выбранного снимка.";
            if(entry.Kind=="ram"&&Index("restore_scope")==1)return "Полное состояние требует тех же настроек. Автоматическая замена параметров доступна для снимков только дисков.";
            string missing=Disabled(entry.Kind=="ram"?"restore_ram":Checked("start_after")?"restore_start":"restore","Выбранный режим восстановления");if(missing!=null)return missing;
            if(Index("restore_scope")==1&&(missing=Disabled("restore_config","Восстановление параметров VM"))!=null)return missing;
            if(entry.Kind=="ram"&&(missing=Disabled("restore_ram","Возобновление полного состояния VM"))!=null)return missing;
            if(entry.Kind=="external"&&(missing=Disabled("restore_external","Восстановление внешней цепочки"))!=null)return missing;
        }else if(action=="delete"){
            if(entry==null)return "Сначала выбери снимок.";if(entry.Protected)return "Точка защищена. Сначала нужно проверить зависимости и снять защиту.";
            return Disabled("delete","Удаление снимков");
        }else if(action=="export"){
            if(TextOf("path").Length==0)return "Выбери новый файл для копии.";
            if(File.Exists(TextOf("path")))return "Выбери новый файл: существующий файл не будет перезаписан.";
            return Disabled("export","Независимый экспорт");
        }else if(action=="schedule"){
            TimeSpan time;if(!TimeSpan.TryParseExact(TextOf("time"),@"hh\:mm",System.Globalization.CultureInfo.InvariantCulture,out time))return "Время нужно указать как ЧЧ:ММ.";
            try{foreach(string key in new[]{"interval","keep_count","keep_days"}){decimal value=((NumberInput)fields[key]).Value;}}catch(InvalidOperationException error){return error.Message;}
            return Disabled("schedule","Расписание и очистка");
        }else if(action=="recover"){
            if(TextOf("operation_id").Length==0)return "Укажи ID известной незавершённой операции.";
            if(!J.A(J.V(catalog,"operations")).Any(item=>J.S(item,"id")==TextOf("operation_id")))return "Эта операция не найдена в полученном журнале. Сначала обнови данные.";
            return Disabled("recover","Аварийное восстановление");
        }else return Disabled(action=="edit"?"metadata":"protect",action=="edit"?"Редактирование названия и описания":"Защита снимков");
        return null;
    }
    void ValidateRequest(){if(apply==null)return;string message=ValidateOptions();apply.Enabled=message==null;reason.ForeColor=message==null?Theme.Muted:Theme.Yellow;reason.Text=message??"Настройки проверены. Действие начнётся только после подтверждения.";}
    bool ConfirmDelete(){
        using(var confirm=new MotionDialog()){
            confirm.Text="Подтверждение удаления";Theme.Form(confirm,520,250);confirm.MinimumSize=new Size(420,220);
            var body=Theme.Flow(true);
            var warning=Theme.Label("Удалить снимок «"+entry.Name+"»?",12,null,true);
            var detail=Theme.Label("Будет удалена только выбранная точка восстановления. Сама VM сохраняется.",10,Theme.Muted);
            body.SizeChanged+=(s,e)=>{int w=Math.Max(180,body.ClientSize.Width);warning.MaximumSize=detail.MaximumSize=new Size(w,0);};
            body.Controls.Add(warning);body.Controls.Add(detail);
            var buttons=Theme.Flow();
            var cancel=Theme.Button("Отмена",()=>{confirm.DialogResult=DialogResult.Cancel;confirm.Close();});
            var proceed=Theme.Button("Удалить",()=>{confirm.DialogResult=DialogResult.OK;confirm.Close();},false,true);
            buttons.Controls.Add(cancel);buttons.Controls.Add(proceed);
            confirm.AcceptButton=proceed;confirm.CancelButton=cancel;
            Theme.AuxiliaryDialog(confirm,body,buttons,"Удалить снимок?",entry.Name,"ПОДТВЕРЖДЕНИЕ");
            confirm.Shown+=(s,e)=>cancel.Focus();
            return confirm.ShowDialog(this)==DialogResult.OK;
        }
    }
    void Accept(){
        ValidateRequest();if(!apply.Enabled)return;
        if(action=="delete"&&!ConfirmDelete())return;
        var options=J.O();foreach(var pair in fields){var check=pair.Value as CheckBox;var number=pair.Value as NumberInput;var selector=pair.Value as ThemedSelector;options[pair.Key]=check!=null?(object)check.Checked:number!=null?(object)(int)number.Value:selector!=null?(object)SelectionValue(pair.Key,selector.SelectedIndex):pair.Key=="description"?pair.Value.Text:pair.Value.Text.Trim();}
        string operation=action=="restore"?(Checked("start_after")?"restore_start":"restore"):action;
        Request=new SnapshotUiRequest(operation,entry==null?null:entry.Raw,options);DialogResult=DialogResult.OK;Close();
    }
    static string SelectionValue(string key,int index){
        switch(key){case "kind":return new[]{"disk","ram","external"}[index];case "consistency":return new[]{"crash","filesystem"}[index];case "restore_scope":return new[]{"disks","disks_and_config"}[index];case "format":return new[]{"qcow2","raw"}[index];case "export_scope":return new[]{"snapshot","current"}[index];case "frequency":return new[]{"daily","weekly","interval"}[index];case "weekday":return new[]{"mon","tue","wed","thu","fri","sat","sun"}[index];case "when_offline":return new[]{"skip","create"}[index];default:throw new InvalidOperationException("Неизвестный выбор операции: "+key);}
    }
}

static class SnapshotUiText {
    public static bool IsStopped(object catalog){return J.S(catalog,"vm_state").Length>0?J.S(catalog,"vm_state")=="stopped":J.D(catalog).ContainsKey("online")&&!J.B(catalog,"online");}
    public static string ConfigurationDiff(object current,object saved){
        if(J.D(saved).ContainsKey("launch")){saved=J.V(saved,"launch");current=J.O(J.D(current).Where(pair=>J.D(saved).ContainsKey(pair.Key)).SelectMany(pair=>new object[]{pair.Key,pair.Value}).ToArray());}
        if(current==null||saved==null)return "Сравнение недоступно: текущие или сохранённые параметры не переданы.";
        var keys=J.D(current).Keys.Union(J.D(saved).Keys).OrderBy(key=>key,StringComparer.Ordinal);var changed=keys.Where(key=>Canonical(J.V(current,key))!=Canonical(J.V(saved,key))||J.D(current).ContainsKey(key)!=J.D(saved).ContainsKey(key)).ToArray();
        return changed.Length==0?"Переданные параметры совпадают.":"Отличаются: "+String.Join(", ",changed);
    }
    static string Canonical(object value){var map=value as Dictionary<string,object>;if(map!=null)return "{"+String.Join(",",map.OrderBy(pair=>pair.Key,StringComparer.Ordinal).Select(pair=>J.Json().Serialize(pair.Key)+":"+Canonical(pair.Value)))+"}";var sequence=value as System.Collections.IEnumerable;if(sequence!=null&&!(value is string))return "["+String.Join(",",sequence.Cast<object>().Select(Canonical))+"]";return J.Json().Serialize(value);}
    public static string Details(SnapshotUiEntry item,object catalog){
        if(item==null)return "Выбери снимок, чтобы увидеть его параметры и ограничения.";
        var text=new StringBuilder();text.AppendLine(item.Name);text.AppendLine(item.DateText);text.AppendLine(item.TypeText+" · "+item.StateText);text.AppendLine("ID: "+item.Id);
        text.AppendLine("\r\nОписание");text.AppendLine(item.Description.Length>0?item.Description:"Описание не сохранено.");
        text.AppendLine("\r\nСостав снимка");var disks=J.A(J.V(item.Raw,"disks"));if(disks.Length>0)text.AppendLine("Дисков: "+disks.Length);
        if(disks.Length>0)foreach(var disk in disks)text.AppendLine(disk is string?(string)disk:J.S(disk,"path",J.S(disk,"name","Диск")));
        else{text.AppendLine("Полный перечень дисков не передан службой.");string path=J.S(J.V(catalog,"context"),"disk_path");if(path.Length>0)text.AppendLine("Основной диск из конфигурации: "+path);}
        foreach(string key in new[]{"size_description","consistency_description","compatibility_description","chain_description","checkpoint_reason","created_by"}){string value=J.S(item.Raw,key);if(value.Length>0)text.AppendLine(value);}
        text.AppendLine("\r\nОграничения");text.AppendLine(item.Kind=="ram"?"Продолжение полного состояния VM требует совместимых RAM, CPU и устройств. Совместимость должна быть подтверждена перед возобновлением.":"RAM и открытые программы не восстанавливаются. Снимок не является независимой резервной копией.");
        text.AppendLine("Внутренний снимок хранится внутри образа: потеря или повреждение образа может затронуть и снимки. Страховочная точка тоже не является отдельной резервной копией.");
        var excluded=J.A(J.V(item.Raw,"excluded"));if(excluded.Length>0){text.AppendLine("\r\nНе включены в снимок");foreach(var resource in excluded)text.AppendLine(J.S(resource,"path",J.S(resource,"device"))+" · "+J.S(resource,"reason"));}
        text.AppendLine("Размер внутренних снимков не равен размеру независимых копий: блоки могут быть общими.");
        text.AppendLine(J.V(item.Raw,"parameters")==null?"Параметры VM в этом снимке не сохранены.":"Для снимка переданы сохранённые параметры VM.");
        if(item.Protected)text.AppendLine("Защищённая или страховочная точка.");string reason=J.S(item.Raw,"reason");if(reason.Length>0)text.AppendLine(reason);return text.ToString();
    }
    public static string Operations(object catalog){var operations=J.A(J.V(catalog,"operations"));if(operations.Length==0)return J.D(catalog).ContainsKey("operations")?"Служба не сообщает о незавершённых операциях.":"Служба ещё не передаёт журнал незавершённых операций. Это не подтверждение отсутствия проблем.";return String.Join("\r\n\r\n",operations.Select(item=>"ID: "+J.S(item,"id")+"\r\n"+J.S(item,"phase")+"\r\n"+J.S(item,"detail")));}
}

sealed class SnapshotsWindow : MotionDialog {
    internal readonly SnapshotCatalogView View;
    internal static int CatalogLoadTimeoutMilliseconds{get{return SnapshotCatalogView.CatalogLoadTimeoutMilliseconds;}set{SnapshotCatalogView.CatalogLoadTimeoutMilliseconds=value;}}
    internal SnapshotsWindow(ISnapshotUiService service,string name,object initial=null,bool boot=false){
        Text="Снимки | "+name;Theme.Form(this,1000,700);View=new SnapshotCatalogView(service,name,initial,boot);Controls.Add(View);
        var header=View.Controls.OfType<ReferenceHeader>().Single();new ReferenceDialogChrome(this,header);new ReferenceDialogBackdrop(this);Presentation.Header=header;
        View.CloseRequested+=Close;Shown+=(s,e)=>View.SetHostVisible(true);VisibleChanged+=(s,e)=>{if(IsHandleCreated)View.SetHostVisible(Visible&&WindowState!=FormWindowState.Minimized);};Resize+=(s,e)=>{if(IsHandleCreated)View.SetHostVisible(Visible&&WindowState!=FormWindowState.Minimized);};
        FormClosing+=(s,e)=>{if(!View.CanClose())e.Cancel=true;};FormClosed+=(s,e)=>View.SetHostVisible(false);KeyPreview=true;
    }
    public SnapshotsWindow(MainWindow main,string name,object result,bool boot=false):this(new LegacySnapshotUiService(main,name),name,result,boot){}
    internal Task Reload(){return View.Reload();}
    internal Task Perform(SnapshotUiRequest request){return View.Perform(request);}
}

sealed class SnapshotCatalogView : UserControl,IToolVisibility,IToolNavigationGuard {
    readonly ISnapshotUiService service;readonly string name;readonly bool boot;object catalog;
    readonly SnapshotUiList list=new SnapshotUiList();readonly FieldInput search=new FieldInput{SearchIcon=true,Placeholder="Поиск снимков…"};
    readonly ThemedSelector filter=Theme.Combo("Все типы","Только диски","Полное состояние / RAM","Внешние"),sort=Theme.Combo("Сначала новые","Сначала старые","По названию");
    readonly ChoiceStrip filterChoices=new ChoiceStrip(4,"Все","Диски","RAM","Внешние"),sortChoices=new ChoiceStrip(3,"Новые","Старые","По имени");
    readonly Label note=Theme.Label("",10,Theme.Muted),summary=Theme.Label("",9,Theme.Muted),state=Theme.Label("",10,Theme.Link);
    readonly SnapshotDetailsCard detail=new SnapshotDetailsCard();readonly ScrollSurface detailScroll;readonly Button create,restore,remove,refresh,more,cancel;ReferenceOperationWindow operationWindow;
    readonly Label empty=Theme.Label("",11,Theme.Muted);
    readonly ToolTip tips=Theme.ToolTip();readonly ContextMenuStrip menu=NightMenuRenderer.Create();readonly List<SnapshotUiEntry> rows=new List<SnapshotUiEntry>();
    bool busy,closing,loading,failed;string operationId;SnapshotUiEntry selected;readonly FlowLayoutPanel buttons=Theme.Flow();
    internal SnapshotCatalogView(ISnapshotUiService service,string name,object initial=null,bool boot=false,bool embedded=false){
        this.service=service;this.name=name;this.boot=boot;catalog=initial;refreshOnFirstActivation=embedded;Dock=DockStyle.Fill;BackColor=Theme.Bg;
        sortChoices.Bind(sort);search.AccessibleName="Поиск снимков";filter.AccessibleName="Тип снимка";
        var content=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Padding=new Padding(16,8,16,0)};
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));content.RowStyles.Add(new RowStyle(SizeType.AutoSize));content.RowStyles.Add(new RowStyle(SizeType.Absolute,64));content.RowStyles.Add(new RowStyle(SizeType.Percent,100));content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        state.Visible=summary.Visible=false;
        var toolbar=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=Padding.Empty};toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,190));search.CornerRadius=filter.CornerRadius=Theme.ControlRadius;filter.TextOffsetY=-2;search.Margin=new Padding(0,0,12,0);filter.Margin=Padding.Empty;search.Dock=DockStyle.Top;search.Height=40;filter.Dock=DockStyle.Top;filter.Height=40;toolbar.Controls.Add(search,0,0);toolbar.Controls.Add(filter,1,0);content.Controls.Add(toolbar,0,1);
        var body=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,Margin=Padding.Empty};body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,320));var listPanel=new RoundedZone{Plain=true,Dock=DockStyle.Fill,Margin=new Padding(0,0,10,0),Padding=Padding.Empty,BackColor=Theme.Panel};list.Margin=Padding.Empty;list.BackColor=Theme.Panel;listPanel.Controls.Add(list);empty.BackColor=Color.Transparent;empty.AutoSize=false;empty.Dock=DockStyle.Fill;empty.TextAlign=ContentAlignment.MiddleCenter;empty.Padding=new Padding(20);listPanel.Controls.Add(empty);body.Controls.Add(listPanel,0,0);detail.Font=MotionPaint.Font("Segoe UI",11);detail.Margin=Padding.Empty;detailScroll=new ScrollSurface(detail){Dock=DockStyle.Fill,Margin=Padding.Empty,BackColor=Theme.Bg};body.Controls.Add(detailScroll,1,0);content.Controls.Add(body,0,2);
        note.Margin=new Padding(0,12,0,8);note.Dock=DockStyle.Top;content.Controls.Add(note,0,3);
        create=Theme.Button("Создать снимок",()=>OpenOperation("create"),true);((PolarButton)create).IconName="dialog:plus";refresh=Theme.Button("Обновить",async()=>await Reload());restore=Theme.Button("Восстановить",()=>OpenOperation("restore"));remove=Theme.Button("Удалить",()=>OpenOperation("delete"),false,true);
        more=Theme.Button("Ещё…",()=>menu.Show(more,new Point(0,more.Height)));cancel=Theme.Button("Отменить операцию",async()=>await Cancel());cancel.Visible=false;
        foreach(var button in new[]{create,refresh,restore,remove,more,cancel})buttons.Controls.Add(button);if(!embedded)buttons.Controls.Add(Theme.Button("Закрыть",()=>{if(CanClose()&&CloseRequested!=null)CloseRequested();}));
        NightMenuRenderer.Add(menu,"Подробности",(sender,args)=>ShowInfo("details"));NightMenuRenderer.Add(menu,"Название и описание…",(sender,args)=>OpenOperation("edit"));NightMenuRenderer.Add(menu,"Защита снимка…",(sender,args)=>OpenOperation("protect"));
        NightMenuRenderer.Add(menu,"Независимая копия…",(sender,args)=>OpenOperation("export"));NightMenuRenderer.Add(menu,"Параметры VM · сравнить",(sender,args)=>ShowInfo("config"));
        NightMenuRenderer.Add(menu,"Принять старый снимок…",(sender,args)=>OpenOperation("adopt"));
        NightMenuRenderer.Add(menu,"Расписание и хранение…",(sender,args)=>OpenOperation("schedule"));NightMenuRenderer.Add(menu,"История операций",(sender,args)=>ShowInfo("history"));NightMenuRenderer.Add(menu,"Незавершённые операции…",(sender,args)=>OpenOperation("recover"));NightMenuRenderer.Add(menu,"О снимках и резервных копиях",(sender,args)=>ShowInfo("help"));
        if(embedded){content.Padding=new Padding(0,8,0,0);buttons.Dock=DockStyle.Bottom;buttons.Padding=new Padding(0,12,0,0);Controls.Add(content);Controls.Add(buttons);}else Theme.Dialog(this,content,buttons,boot?"Точки восстановления":"Снимки",name);
        ClientSizeChanged+=(sender,args)=>{buttons.MaximumSize=new Size(Math.Max(1,ClientSize.Width),0);note.MaximumSize=new Size(Math.Max(1,content.ClientSize.Width-content.Padding.Horizontal),0);};
        search.TextChanged+=(sender,args)=>RenderList();filter.SelectedIndexChanged+=(sender,args)=>RenderList();sort.SelectedIndexChanged+=(sender,args)=>RenderList();list.SelectedIndexChanged+=(sender,args)=>{selected=list.SelectedItem as SnapshotUiEntry;RenderDetail();};list.DoubleClick+=(sender,args)=>ShowInfo("details");
        NightMenuRenderer.Add(menu,"Сортировка · новые",(sender,args)=>sort.SelectedIndex=0);NightMenuRenderer.Add(menu,"Сортировка · старые",(sender,args)=>sort.SelectedIndex=1);NightMenuRenderer.Add(menu,"Сортировка · по имени",(sender,args)=>sort.SelectedIndex=2);
        service.Progress+=Progress;
        if(initial!=null)Fill(initial);else{loading=true;state.Text="Читаю состояние…";RenderDetail();empty.Text="Загружаем снимки…";UpdateActions();}
    }
    internal event Action CloseRequested;
    bool hostVisible,activated,resourcesDisposed;readonly bool refreshOnFirstActivation;int readGeneration;CancellationTokenSource pendingRead;
    internal bool WriteBusy{get{return busy&&!loading;}}
    public bool CanDeactivate{get{return !WriteBusy;}}
    internal bool CanClose(){if(!WriteBusy)return true;note.Text="Дождись завершения операции. Закрытие окна не должно прерывать запись дисков.";return false;}
    public void SetHostVisible(bool visible){
        if(hostVisible==visible||IsDisposed)return;hostVisible=visible;
        if(!visible){pendingExport=false;if(loading){readGeneration++;if(pendingRead!=null)pendingRead.Cancel();var lifetime=service as ISnapshotReadLifetime;if(lifetime!=null)lifetime.CancelLoad();busy=loading=false;UpdateActions();}return;}
        bool refresh=activated||catalog==null||refreshOnFirstActivation;activated=true;if(refresh&&!busy)ObserveLateRead(Reload());
    }
    protected override bool ProcessCmdKey(ref Message message,Keys keyData){if(keyData==Keys.F5&&!busy){refresh.PerformClick();return true;}if(keyData==Keys.Escape&&!busy&&CloseRequested!=null){CloseRequested();return true;}return base.ProcessCmdKey(ref message,keyData);}
    void Fill(object value){catalog=value;rows.Clear();foreach(var row in J.A(J.V(value,"rows")))rows.Add(new SnapshotUiEntry(row));failed=false;loading=false;RenderList();}
    void RenderList(){
        string previous=selected==null?null:selected.Id;IEnumerable<SnapshotUiEntry> visible=rows;
        string query=search.Text.Trim();if(query.Length>0)visible=visible.Where(row=>(row.Name+" "+row.Description+" "+row.Id).IndexOf(query,StringComparison.CurrentCultureIgnoreCase)>=0);
        if(filter.SelectedIndex>0){string kind=new[]{"disk","ram","external"}[filter.SelectedIndex-1];visible=visible.Where(row=>row.Kind==kind);}
        visible=sort.SelectedIndex==2?visible.OrderBy(row=>row.Name,StringComparer.CurrentCultureIgnoreCase).ThenBy(row=>row.Id):sort.SelectedIndex==1?visible.OrderBy(row=>row.Date).ThenBy(row=>row.Id):visible.OrderByDescending(row=>row.Date).ThenBy(row=>row.Id);
        list.BeginUpdate();try{list.Items.Clear();foreach(var row in visible)list.Items.Add(row);int index=list.Items.Cast<SnapshotUiEntry>().ToList().FindIndex(row=>row.Id==previous);if(list.Items.Count>0)list.SelectedIndex=index<0?0:index;else selected=null;}finally{list.EndUpdate();}
        summary.Text="Снимков: "+rows.Count+" · показано: "+list.Items.Count+" · внутренние снимки — qcow2";
        string vm=J.S(catalog,"vm_state",J.B(catalog,"online")?"running":SnapshotUiText.IsStopped(catalog)?"stopped":"unknown");state.Text=failed?"Не удалось получить список":vm=="paused"?"VM на паузе":vm=="stopped"?"VM выключена":vm=="running"?"VM работает":"Состояние VM не подтверждено";
        RenderDetail();
    }
    void RenderDetail(){
        var listPanel=list.Parent;var body=listPanel.Parent as TableLayoutPanel;bool unavailable=failed&&catalog==null;bool blank=unavailable||list.Items.Count==0;
        listPanel.Margin=blank?Padding.Empty:new Padding(0,0,16,0);
        if(body!=null){detailScroll.Visible=detail.Visible=!blank;body.SetColumnSpan(listPanel,blank?2:1);}

        empty.Visible=unavailable||list.Items.Count==0;list.Visible=!empty.Visible;empty.Text=unavailable?"Список снимков недоступен.\r\nНажми «Обновить», чтобы повторить чтение.":rows.Count==0?"Снимков пока нет.\r\nСоздай первую точку восстановления.":"Нет совпадений.\r\nИзмени поиск или фильтр.";
        detail.Text=selected==null?(failed?"Список недоступен. Нажми «Обновить», чтобы повторить чтение.":rows.Count==0?"Снимков пока нет.\r\n\r\nСоздание доступно только для поддерживаемой конфигурации. Снимки дисков не сохраняют RAM и не заменяют резервную копию.":"Нет совпадений. Измени поиск или фильтр."):SnapshotUiText.Details(selected,catalog);
        detail.ShowEntry(selected);tips.SetToolTip(detail,selected==null?"":selected.Name);UpdateActions();
    }
    void UpdateActions(){
        bool usable=!busy&&!loading&&!failed;create.Enabled=usable;refresh.Enabled=!busy;more.Enabled=usable;remove.Enabled=usable&&selected!=null&&!selected.Protected;
        restore.Enabled=usable&&selected!=null&&selected.State=="ready"&&(SnapshotUiText.IsStopped(catalog)||(selected.Kind=="ram"&&new[]{"paused","prelaunch"}.Contains(J.S(catalog,"vm_state"))))&&!J.B(catalog,"recovery_required");search.Enabled=filter.Enabled=sort.Enabled=list.Enabled=!busy||loading;
        if(!busy&&!failed){
            bool recovery=J.B(catalog,"recovery_required");note.ForeColor=recovery?Theme.Yellow:Theme.Muted;
            note.Text=recovery?"Нужна проверка незавершённой операции. Восстановление заблокировано.":J.B(catalog,"online")?"Снимки дисков доступны онлайн. RAM требует паузы и совместимой TCG-конфигурации.":"VM выключена. Для офлайн-операций требуется место под полные рабочие копии. Внешние слои и полное состояние имеют отдельные ограничения.";
        }
        tips.SetToolTip(restore,restore.Enabled?"Открыть подтверждение восстановления выбранной точки.":J.B(catalog,"recovery_required")?"Сначала проверь незавершённую операцию.":selected==null?"Выбери снимок.":"Восстановление недоступно для этого снимка или состояния VM.");
        foreach(ToolStripItem item in menu.Items)if(new[]{"Подробности","Название и описание…","Защита снимка…","Параметры VM · сравнить"}.Contains(item.Text))item.Enabled=selected!=null;
        foreach(ToolStripItem item in menu.Items)if(item.Text=="Независимая копия…")item.Enabled=usable&&service.Supports("export")&&SnapshotUiText.IsStopped(catalog)&&!J.B(catalog,"recovery_required");
        foreach(ToolStripItem item in menu.Items)if(item.Text=="Принять старый снимок…")item.Enabled=selected!=null&&selected.Id.StartsWith("legacy-",StringComparison.Ordinal);
    }
    internal static int CatalogLoadTimeoutMilliseconds=18000;
    static void ObserveLateRead(Task task){task.ContinueWith(done=>{var ignored=done.Exception;},TaskContinuationOptions.OnlyOnFaulted);}
    internal async Task Reload(){
        if(busy||closing||IsDisposed)return;int generation=++readGeneration;busy=loading=true;note.ForeColor=Theme.Muted;UpdateActions();var delays=new CancellationTokenSource();pendingRead=delays;
        try{var load=service.Load();var deadline=Task.Delay(CatalogLoadTimeoutMilliseconds,delays.Token);if(await Task.WhenAny(load,deadline,Task.Delay(180,delays.Token))!=load&&!closing&&!IsDisposed&&generation==readGeneration)note.Text="Читаю каталог снимков…";
            if(await Task.WhenAny(load,deadline)!=load){ObserveLateRead(load);if(generation!=readGeneration||closing||IsDisposed)return;var lifetime=service as ISnapshotReadLifetime;if(lifetime!=null)lifetime.CancelLoad();throw new TimeoutException("Служба не ответила за отведённое время. Повтори чтение каталога.");}var result=await load;if(!closing&&!IsDisposed&&generation==readGeneration)Fill(result);}
        catch(OperationCanceledException){}
        catch(Exception error){if(!closing&&!IsDisposed&&generation==readGeneration){failed=true;note.ForeColor=Theme.Red;note.Text="Не удалось прочитать снимки: "+error.Message;if(catalog==null){state.Text="Список недоступен";list.Visible=false;empty.Visible=true;empty.Text="Список снимков недоступен.\r\nНажми «Обновить», чтобы повторить чтение.";detail.Text="Ни один снимок не изменён этим запросом. Повтори чтение после проверки доступности VM и дисков.";}}}
        finally{if(Object.ReferenceEquals(pendingRead,delays))pendingRead=null;delays.Cancel();delays.Dispose();if(!IsDisposed&&generation==readGeneration){busy=loading=false;UpdateActions();if(pendingExport){pendingExport=false;ExportCurrent(name);}}}
    }
    internal async Task Perform(SnapshotUiRequest request){
        if(busy)return;busy=true;operationId=null;note.ForeColor=Theme.Muted;note.Text="Ожидаю подтверждённый результат операции…";UpdateActions();
        bool confirmed=false,cancelled=false;
        if(request.Action=="create"){if(operationWindow!=null)operationWindow.Dispose();operationWindow=new ReferenceOperationWindow(name,Cancel);operationWindow.Show(this);}
        var operationView=request.Action=="create"?operationWindow:null;
        try{var result=await service.Execute(request);confirmed=true;if(IsDisposed)return;string checkpoint=J.S(result,"checkpoint");
            var updated=await service.Load();if(IsDisposed)return;Fill(updated);
            note.Text="Операция завершена."+(checkpoint.Length>0?" Страховочная точка: "+checkpoint:request.Action.StartsWith("restore",StringComparison.Ordinal)?" Имя страховочной точки не передано в ответе; проверь живые логи VM.":"")+(request.Action=="export"?"\r\nКопия сохранена: "+J.S(result,"path"):"");
        }catch(OperationCanceledException){cancelled=true;if(!IsDisposed){note.ForeColor=Theme.Muted;note.Text="Отменено до изменения дисков.";}}
        catch(Exception error){if(!IsDisposed){failed=true;note.ForeColor=Theme.Red;note.Text=(confirmed?"Операция подтверждена, но обновить список не удалось: ":"Операция не подтверждена: ")+error.Message+(operationId==null?"":"\r\nID: "+operationId)+"\r\nОбнови список перед повтором.";}}
        finally{if(operationView!=null&&!operationView.IsDisposed)operationView.Finish(confirmed?"completed":cancelled?"cancelled":"error",note.Text);if(!IsDisposed){busy=false;cancel.Visible=false;UpdateActionsAfterOperation();}}
    }
    void UpdateActionsAfterOperation(){string message=note.Text;Color color=note.ForeColor;UpdateActions();note.Text=message;note.ForeColor=color;}
    bool pendingExport;
    internal async void ExportCurrent(string machine){
        if(name!=machine||WriteBusy||IsDisposed)return;
        if(loading){pendingExport=true;return;}
        if(failed||catalog==null)return;
        if(!SnapshotUiText.IsStopped(catalog)){
            note.Text="Для экспорта в ZIP полностью выключи ВМ. Паузы недостаточно.";return;
        }
        using(var dialog=new SnapshotOperationDialog(service,"export",null,catalog)){
            if(dialog.ShowDialog(this)==DialogResult.OK)await Perform(dialog.Request);
        }
    }
    async void OpenOperation(string action){
        if(busy)return;if(action!="create"&&action!="schedule"&&action!="recover"&&action!="export"&&selected==null)return;
        using(var dialog=new SnapshotOperationDialog(service,action,selected,catalog)){if(dialog.ShowDialog(this)==DialogResult.OK)await Perform(dialog.Request);}
    }
    void ShowInfo(string action){
        if(busy)return;using(var dialog=new SnapshotInformationDialog(action,selected,catalog)){dialog.ShowDialog(this);}
    }
    void Progress(SnapshotUiProgress progress){
        if(IsDisposed||closing||!IsHandleCreated)return;if(InvokeRequired){BeginInvoke(new Action(()=>Progress(progress)));return;}if(!busy)return;
        operationId=progress.OperationId;note.Text=progress.Phase??"Выполняется операция…";
        if(progress.Done.HasValue&&progress.Total.HasValue&&progress.Total.Value>0)note.Text+=" · "+Math.Min(100,Math.Max(0,progress.Done.Value*100.0/progress.Total.Value)).ToString("0")+"%";
        cancel.Visible=progress.CanCancel&&service.Supports("cancel")&&!String.IsNullOrEmpty(operationId);cancel.Enabled=cancel.Visible;if(operationWindow!=null&&!operationWindow.IsDisposed)operationWindow.Progress(progress,cancel.Enabled);
    }
    async Task Cancel(){if(!busy||!service.Supports("cancel")||String.IsNullOrEmpty(operationId))return;cancel.Enabled=false;try{await service.Execute(new SnapshotUiRequest("cancel",null,J.O("operation_id",operationId)));note.Text="Отмена запрошена. Ожидаю безопасного завершения текущего шага…";}catch(Exception error){note.Text="Не удалось подтвердить отмену: "+error.Message;}}
    protected override void Dispose(bool disposing){if(disposing&&!resourcesDisposed){resourcesDisposed=true;closing=true;readGeneration++;if(pendingRead!=null)pendingRead.Cancel();var lifetime=service as ISnapshotReadLifetime;if(lifetime!=null)lifetime.CancelLoad();service.Progress-=Progress;if(operationWindow!=null)operationWindow.Dispose();filterChoices.Dispose();sortChoices.Dispose();sort.Dispose();tips.Dispose();menu.Dispose();}base.Dispose(disposing);}
}

sealed class SnapshotInformationDialog : MotionDialog {
    public SnapshotInformationDialog(string mode,SnapshotUiEntry entry,object catalog){
        Text=mode=="config"?"Параметры VM":mode=="history"?"История снимков":mode=="help"?"О снимках":"Подробности снимка";Theme.Form(this,920,710);
        var content=new Panel{Dock=DockStyle.Fill,Padding=Theme.ContentInset};var buttons=Theme.Flow();
        if(mode=="config"){
            var table=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=3};table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));table.RowStyles.Add(new RowStyle(SizeType.AutoSize));table.RowStyles.Add(new RowStyle(SizeType.AutoSize));table.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            var difference=Theme.Label(SnapshotUiText.ConfigurationDiff(J.V(catalog,"context"),entry==null?null:J.V(entry.Raw,"parameters")),10,Theme.Yellow);table.Controls.Add(difference,0,0);table.SetColumnSpan(difference,2);table.SizeChanged+=(sender,args)=>difference.MaximumSize=new Size(Math.Max(1,table.Width),0);table.Controls.Add(Theme.Label("Текущие параметры",10,Theme.Muted),0,1);table.Controls.Add(Theme.Label("В выбранном снимке",10,Theme.Muted),1,1);
            foreach(int column in new[]{0,1}){object data=column==0?J.V(catalog,"context"):entry==null?null:J.V(entry.Raw,"parameters");var editor=Theme.Editor(data==null?"Параметры не переданы службой.":Pretty(data));editor.ReadOnly=true;editor.Margin=new Padding(column==0?0:8,0,column==0?8:0,0);table.Controls.Add(editor,column,2);Shown+=(sender,args)=>editor.Input.Select(0,0);}content.Controls.Add(table);
        }else{
            string text=mode=="history"?History(catalog):mode=="help"?"Снимок дисков\r\nВозвращает данные дисков. RAM, открытые программы и несохранённые данные в памяти не возвращаются.\r\n\r\nПолное состояние VM\r\nСохраняет RAM и устройства только при подтверждённой поддержке backend, QEMU и конфигурации.\r\n\r\nНезависимая резервная копия\r\nОтдельный проверенный образ, который не зависит от сохранности исходного файла. Внутренний снимок qcow2 такой копией не является.\r\n\r\nСогласованность\r\nБез подготовки через Guest Agent нельзя обещать согласованность незавершённых операций приложений.\r\n\r\nСтраховочная точка\r\nНужна перед восстановлением. Не удаляй её, если результат восстановления не подтверждён.":SnapshotUiText.Details(entry,catalog);
            var editor=Theme.Editor(text);editor.ReadOnly=true;content.Controls.Add(editor);Shown+=(sender,args)=>editor.Input.Select(0,0);buttons.Controls.Add(Theme.Button("Копировать текст",()=>Clipboard.SetText(text)));
        }
        buttons.Controls.Add(Theme.Button("Закрыть",Close));Theme.AuxiliaryDialog(this,content,buttons,Text,entry==null?"Информация не изменяет VM и диски":entry.Name);
    }
    static string History(object catalog){var history=J.A(J.V(catalog,"history"));if(history.Length==0)return J.D(catalog).ContainsKey("history")?"История операций пока пуста.":"История ещё не передаётся backend. Действия не подменяются демонстрационными записями.";return String.Join("\r\n\r\n",history.Select(item=>J.S(item,"date")+" · "+J.S(item,"action")+" · "+J.S(item,"state")+"\r\n"+J.S(item,"detail")+"\r\nID: "+J.S(item,"id")));}
    static string Pretty(object value){return String.Join(Environment.NewLine,J.D(value).Select(pair=>pair.Key+": "+J.Json().Serialize(pair.Value)));}
}

sealed partial class MainWindow {
    ZipRestoreDialog zipRestore;
    void OpenZipRestore(){
        if(Backend==null)return;
        if(zipRestore!=null&&!zipRestore.IsDisposed){zipRestore.Activate();return;}
        zipRestore=new ZipRestoreDialog((command,args)=>Backend.CallAsync(command,args),ZipRestored);
        zipRestore.Show(this);
    }
    void ZipRestored(string name){
        CancelRead("library");
        Read("Обновляю библиотеку…",()=>Backend.Call("list"),result=>{
            if(standMode)libraryMode.Checked=false;
            search.Text="";
            Fill(result);
            SelectVm(name);
            footer.Text="Восстановлена ВМ "+name+".";
            if(selected==name&&Row(name)!=null&&MessageBox.Show(this,
                "Запустить новую ВМ "+name+" с диска? Исходная ВМ останется без изменений.",
                "Восстановление завершено",MessageBoxButtons.YesNo,MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2)==DialogResult.Yes)StartVm(name,quick:true);
        },error=>footer.Text="ВМ "+name+" создана. Не удалось обновить библиотеку: "+error.Message,"library");
    }
    internal void TrackRestore(int delta){SnapshotJobs+=delta;}
}

sealed class TransferFeedback {
    internal readonly ReferenceDataCard Summary=new ReferenceDataCard();
    Control summaryBlock;
    internal void AddSummary(TableLayoutPanel fields){
        summaryBlock=Theme.Row(fields,"",Summary,true);
        Clear();
    }
    internal void Clear(){
        summaryBlock.Visible=false;
        Message("");
    }
    internal void Present(object plan,string name,string target){
        var disks=J.L(plan,"disk_count",J.A(J.V(plan,"disks")).Length);
        var required=J.L(plan,"required_bytes");
        var free=J.L(plan,"free_bytes");
        Summary.Present(new[]{"Новая ВМ","Диски","Место на диске","Папка"},
            new[]{name,disks+" · "+J.S(plan,"controller","VirtIO")+" · QCOW2",
                Size(required)+" нужно · "+Size(free)+" свободно",target});
        summaryBlock.Visible=true;
        Message(J.A(J.V(plan,"conflicts")).Length==0?"Можно продолжить":"Проверь замечания в составе копии");
    }
    internal readonly Label Hint=Theme.Label("",9,Theme.Muted);
    internal readonly Label Status=Theme.Label("",10,Theme.Text);
    internal readonly ThemeProgressBar Bar=new ThemeProgressBar {Height=7,Dock=DockStyle.Top,Visible=false};
    internal void Name(TableLayoutPanel fields,FieldInput input){
        var block=(TableLayoutPanel)Theme.Row(fields,"Короткое имя ВМ",input,true);
        Hint.Margin=new Padding(0,4,0,0);Hint.Dock=DockStyle.Top;
        block.Controls.Add(Hint,0,2);
        Hint.Text="Начни с буквы · a–z, цифры, _ и -";
        input.TextChanged+=(s,e)=>Validate(input);
    }
    internal bool Validate(FieldInput input){
        var error=CreateDialog.ValidateShortName(input.Text);
        Hint.Text=error??"Имя подходит";
        Hint.ForeColor=error==null?Theme.Green:Theme.Red;
        return error==null;
    }
    internal void Attach(TableLayoutPanel fields){
        var block=(TableLayoutPanel)Theme.Row(fields,"",Status,true);
        Bar.Margin=new Padding(0,6,0,0);
        block.Controls.Add(Bar,0,1);
    }
    internal void Message(string text){
        Status.Text=text;Bar.Visible=false;
    }
    static string Size(long bytes){
        return bytes>=1073741824L?(bytes/1073741824d).ToString("0.##")+" ГБ":(bytes/1048576d).ToString("0.##")+" МБ";
    }
    internal void Update(object row,bool cancelling){
        var phase=J.S(row,"phase");
        long total=J.L(row,"total"),done=Math.Max(0,Math.Min(total,J.L(row,"completed")));
        string text=cancelling?"Отмена запрошена · "+phase:phase;
        Bar.Style=total>0?ProgressBarStyle.Continuous:ProgressBarStyle.Marquee;
        if(total>0){
            Bar.Value=(int)(100d*done/total);
            text+=" · "+(J.S(row,"unit")=="disks"?done+" из "+total:Size(done)+" из "+Size(total))+" · "+Bar.Value+"%";
        }
        Status.Text=text;Bar.Visible=true;Bar.Invalidate();
    }
}


sealed class ZipRestoreDialog : MotionDialog {
    readonly Func<string,object,Task<object>> call;
    readonly Action<string> restored;
    readonly FieldInput source=Theme.Input(),machine=Theme.Input(),target=Theme.Input();
    internal readonly TransferFeedback feedback=new TransferFeedback();
    readonly ThemedEditor details=Theme.Editor();
    readonly Button preview,apply,cancel;
    readonly TableLayoutPanel fields=Theme.Fields();
    readonly ScrollSurface view;
    string operation;
    bool running,checking,requested;
    public ZipRestoreDialog(Func<string,object,Task<object>> rpc,Action<string> success){
        call=rpc;restored=success;Text="Восстановить ВМ из ZIP";Theme.Form(this,880,730);
        Theme.Row(fields,"Архив QemuM",Theme.Browse(source,false,"Копия QemuM|*.zip"),true);
        feedback.Name(fields,machine);
        Theme.Row(fields,"Новая папка дисков",Theme.Browse(target,false,"",PickFolder),true);
        feedback.AddSummary(fields);
        details.ReadOnly=true;details.Height=156;
        Theme.Row(fields,"Состав копии",details,true);
        feedback.Attach(fields);
        var buttons=Theme.Flow();
        preview=Theme.Button("Предпросмотр",async()=>await Preview());
        apply=Theme.Button("Восстановить",async()=>await Restore(),true);
        cancel=Theme.Button("Отмена",async()=>await CancelJob());
        buttons.Controls.Add(preview);buttons.Controls.Add(apply);buttons.Controls.Add(cancel);
        foreach(var input in new[]{source,machine,target})input.TextChanged+=(s,e)=>InvalidatePreview();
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
    void ShowResult(){
        view.PerformLayout();
        view.ScrollOffset=view.ScrollBar.Maximum;
    }
    void InvalidatePreview(){
        operation=null;apply.Enabled=false;feedback.Clear();details.Text="Проверь архив и место назначения перед восстановлением.";
    }
    internal async Task Preview(){
        if(checking||running)return;
        InvalidatePreview();
        if(!feedback.Validate(machine)){view.PerformLayout();view.ScrollOffset=0;machine.Focus();return;}
        feedback.Message("Проверяю параметры…");checking=true;preview.Enabled=fields.Enabled=false;
        try{
            var plan=await call("zip_restore_preview",J.O("path",source.Text.Trim(),"target",target.Text.Trim(),"name",machine.Text.Trim()));
            if(IsDisposed)return;
            feedback.Present(plan,machine.Text.Trim(),target.Text.Trim());
            details.Text=J.S(plan,"detail");operation=J.S(plan,"operation_id");
            apply.Enabled=operation.Length>0&&J.A(J.V(plan,"conflicts")).Length==0;
        }catch(Exception error){if(!IsDisposed)feedback.Message(error.Message);}
        finally{
            checking=false;
            if(!IsDisposed){
                preview.Enabled=fields.Enabled=true;
                ShowResult();
            }
        }
    }
    object Args(){return J.O("name",machine.Text.Trim(),"operation_id",operation);}
    internal async Task CancelJob(){
        if(!running){Close();return;}
        if(!cancel.Enabled||requested)return;
        requested=true;cancel.Enabled=false;
        try{await call("snapshot_cancel",Args());}
        catch(Exception error){if(!IsDisposed){requested=false;feedback.Message(error.Message);}}
    }
    internal async Task Restore(){
        if(running||!apply.Enabled)return;
        if(!(System.Threading.SynchronizationContext.Current is WindowsFormsSynchronizationContext))
            System.Threading.SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        var main=Owner as MainWindow;
        running=true;requested=false;preview.Enabled=apply.Enabled=cancel.Enabled=false;
        foreach(Control block in fields.Controls)
            if(!block.Contains(feedback.Summary)&&!block.Contains(details)&&!block.Contains(feedback.Status))block.Enabled=false;
        ShowResult();
        if(main!=null)main.TrackRestore(1);
        string completed=null;
        try{
            feedback.Message("Запуск проверки…");
            await call("snapshot_job_start",Args());
            for(;;){
                if(IsDisposed)return;
                var status=await call("snapshot_job_status",Args());
                if(IsDisposed)return;
                if(J.B(status,"done")){
                    if(J.S(status,"error").Length>0)throw new InvalidOperationException(J.S(status,"error"));
                    completed=J.S(J.V(status,"result"),"name");
                    if(completed!=machine.Text.Trim()){completed=null;throw new InvalidOperationException("Не подтверждено имя новой ВМ.");}
                    feedback.Message("Восстановлена ВМ "+completed);break;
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
            if(main!=null)main.TrackRestore(-1);
            running=false;operation=null;
            if(!IsDisposed){
                preview.Enabled=cancel.Enabled=true;
                foreach(Control block in fields.Controls)block.Enabled=true;
            }
        }
        if(completed!=null){if(!IsDisposed)Close();restored(completed);}
    }
}

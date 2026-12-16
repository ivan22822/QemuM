using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

static class LaunchProfiles {
    sealed class State {
        public List<object> Rows;public object Current;public bool Loading;
    }
    static object[] Defaults(){return new[]{
        J.O("id","whpx","label","WHPX","settings",J.O("accelerator","whpx","cpu","host","options","")),
        J.O("id","auto","label","Авто","settings",null),
        J.O("id","tcg","label","TCG","settings",J.O("accelerator","tcg","cpu","max","options","thread=multi")),
        J.O("id","whpx-compatible","label","WHPX · совместимый","settings",J.O("accelerator","whpx","cpu","host","options","kernel-irqchip=off")),
        J.O("id","whpx-windows","label","WHPX · Windows (kernel-irqchip=off)","settings",J.O("accelerator","whpx","cpu","host","options","kernel-irqchip=off")),
        J.O("id","whpx-cpu-limited","label","WHPX · без APX/MPX (экспериментальный)","settings",J.O("accelerator","whpx","cpu","host,mpx=off,apxf=off","options","")),
        J.O("id","whpx-qemu64","label","WHPX · qemu64 + SSE4/POPCNT","settings",J.O("accelerator","whpx","cpu","qemu64,+ssse3,+sse4.1,+sse4.2,+popcnt","options",""))};}
    public static ThemedSelector Selector(){
        var selector=Theme.Combo();var state=new State{Rows=Defaults().ToList()};selector.Tag=state;
        Fill(selector,state.Rows);state.Current=state.Rows.FirstOrDefault();selector.SelectedIndexChanged+=(sender,args)=>{if(!state.Loading&&selector.SelectedIndex>=0&&selector.SelectedIndex<state.Rows.Count)state.Current=state.Rows[selector.SelectedIndex];};return selector;
    }
    static void Fill(ThemedSelector selector,IEnumerable<object> rows){
        var state=(State)selector.Tag;state.Loading=true;state.Rows=rows.ToList();selector.Items.Clear();
        foreach(var row in state.Rows)selector.Items.Add(J.S(row,"label"));selector.SelectedIndex=0;state.Loading=false;
    }
    public static void Load(ThemedSelector selector,object data){
        var state=(State)selector.Tag;string id=J.S(data,"launch_profile","whpx");
        var current=J.O("id",id,"label",J.S(data,"launch_profile_label",state.Rows.Where(row=>J.S(row,"id")==id).Select(row=>J.S(row,"label")).FirstOrDefault()??id),"settings",J.V(data,"launch_profile_settings"));
        int index=state.Rows.FindIndex(row=>J.S(row,"id")==id);
        if(index<0){var rows=state.Rows.ToList();rows.Add(current);Fill(selector,rows);index=rows.Count-1;}
        state.Loading=true;selector.SelectedIndex=index;state.Current=current;state.Loading=false;
    }
    static object CurrentRow(ThemedSelector selector){
        var state=(State)selector.Tag;
        if(state.Current!=null)return state.Current;
        int index=selector.SelectedIndex;
        if(index>=0&&index<state.Rows.Count)return state.Rows[index];
        return state.Rows.FirstOrDefault();
    }
    public static string Value(ThemedSelector selector){return J.S(CurrentRow(selector),"id","whpx");}
    public static void Apply(ThemedSelector selector,Dictionary<string,object> data){
        object row=CurrentRow(selector);if(row==null)return;
        data["launch_profile"]=J.S(row,"id");data["launch_profile_settings"]=J.V(row,"settings");data["launch_profile_label"]=J.S(row,"label");
    }
    public static Control Field(ThemedSelector selector,Backend backend,Form owner){
        var panel=new TableLayoutPanel{Dock=DockStyle.Top,Height=40,ColumnCount=2,Margin=new Padding(0)};
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,102));
        selector.Dock=DockStyle.Fill;selector.Margin=Padding.Empty;panel.Controls.Add(selector,0,0);
        var manage=Theme.Button("Настроить…",()=>{
            try{using(var dialog=new LaunchProfileDialog(backend,Value(selector))){
                if(dialog.ShowDialog(owner)==DialogResult.OK){
                    Fill(selector,J.A(J.V(backend.Call("profile_list",J.O()),"profiles")));
                    var row=dialog.Selected;Load(selector,J.O("launch_profile",J.S(row,"id"),"launch_profile_label",J.S(row,"label"),"launch_profile_settings",J.V(row,"settings")));
                }
            }}catch(Exception error){MessageBox.Show(owner,error.Message,"Профили запуска",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        });manage.Enabled=backend!=null;manage.Dock=DockStyle.Fill;manage.Margin=new Padding(10,0,0,0);manage.MinimumSize=Size.Empty;manage.AutoSize=false;manage.Padding=new Padding(8,0,8,0);panel.Controls.Add(manage,1,0);
        if(backend!=null){
            var cancellation=new System.Threading.CancellationTokenSource();var token=cancellation.Token;bool loaded=false,disposed=false;
            owner.Disposed+=(s,e)=>{if(disposed)return;disposed=true;cancellation.Cancel();cancellation.Dispose();};
            Action load=async()=>{if(loaded||owner.IsDisposed)return;loaded=true;try{
                var result=await Task.Run(()=>Backend.WithReadCancellation(()=>backend.Call("profile_list",J.O()),token));
                if(owner.IsDisposed||selector.IsDisposed||token.IsCancellationRequested)return;
                var state=(State)selector.Tag;object current=CurrentRow(selector);
                var rows=J.A(J.V(result,"profiles")).ToList();if(!rows.Any(row=>J.S(row,"id")==J.S(current,"id")))rows.Add(current);
                Fill(selector,rows);Load(selector,J.O("launch_profile",J.S(current,"id"),"launch_profile_label",J.S(current,"label"),"launch_profile_settings",J.V(current,"settings")));
            }catch(Exception){/* Built-in and currently selected profiles stay usable after a read failure. */}};
            var dialog=owner as MotionDialog;if(dialog!=null&&dialog.Presentation!=null)dialog.Presentation.Presented+=load;else owner.Shown+=(s,e)=>load();
        }
        return panel;
    }
}

sealed class LazyHelpPanel : BufferedPanel {
    Func<Control> build;
    internal LazyHelpPanel(Func<Control> build){this.build=build;Dock=DockStyle.Fill;}
    void Prepare(){if(build==null||!Visible||!IsHandleCreated)return;var create=build;build=null;var view=create();Theme.StyleAuxiliary(view);view.Padding=Padding.Empty;view.Dock=DockStyle.Fill;Controls.Add(view);}
    protected override void OnHandleCreated(EventArgs e){base.OnHandleCreated(e);Prepare();}
    protected override void OnVisibleChanged(EventArgs e){base.OnVisibleChanged(e);Prepare();}
}

sealed class LaunchProfileDialog : MotionDialog {
    readonly Backend backend;readonly ThemedSelector presets=Theme.Combo(),accelerator=Theme.Combo("WHPX","TCG");
    readonly ChoiceStrip acceleratorChoices=new ChoiceStrip(2,"WHPX","TCG");
    readonly FieldInput title=Theme.Input(),cpu=Theme.Input(),options=Theme.Input();
    readonly ThemedEditor description=new ThemedEditor();
    readonly Label hint=Theme.Label("",10,Theme.Muted);object catalog;object[] rows;string editing;
    public object Selected {get;private set;}
    public LaunchProfileDialog(Backend backend,string selected):this(backend,selected,null){}
    internal LaunchProfileDialog(Backend backend,string selected,object initialCatalog){
        this.backend=backend;Text="Профили запуска";Theme.Form(this,780,760);
        acceleratorChoices.Bind(accelerator);acceleratorChoices.Width=330;
        var fields=Theme.Fields();Theme.Row(fields,"Сохранённый профиль",presets,true);Theme.Row(fields,"Название",title,true);
        Theme.Row(fields,"Ускоритель",acceleratorChoices);Theme.Row(fields,"Модель и опции CPU",cpu);
        Theme.Row(fields,"Опции ускорителя",options,true);
        description.Height=130;description.Input.MaxLength=2000;description.AccessibleName="Описание профиля";
        Theme.Row(fields,"Описание — назначение и ограничения профиля",description,true);
        Theme.Row(fields,"",Theme.Label("WHPX: kernel-irqchip=off или nested=off,kernel-irqchip=off\r\nTCG: thread=multi. CPU: host, max или модель с опциями.\r\nБез -accel и -cpu. Доступные опции зависят от сборки QEMU.",10,Theme.Muted),true);
        var actions=Theme.Flow();actions.Controls.Add(Theme.Button("Создать свой",()=>{editing=null;title.Text="Мой профиль";description.Text="";EnableFields(true);hint.Text="Заполни параметры и описание, затем нажми «Сохранить профиль».";}));
        actions.Controls.Add(Theme.Button("Сохранить профиль",()=>Safe(()=>{
            var result=backend.Call("profile_save",J.O("hash",J.S(catalog,"hash"),"profile",J.O("id",editing,"label",title.Text.Trim(),"description",description.Text.Trim(),"settings",J.O("accelerator",accelerator.SelectedIndex==0?"whpx":"tcg","cpu",cpu.Text.Trim(),"options",options.Text.Trim()))));
            Reload(J.S(result,"selected_id"));
        }),true));
        actions.Controls.Add(Theme.Button("Удалить свой",()=>Safe(()=>{
            if(editing==null||!editing.StartsWith("custom-"))throw new InvalidOperationException("Удалять можно только свои сохранённые профили.");
            if(MessageBox.Show(this,"Удалить профиль из каталога? Настроенные VM сохранят свои параметры.","Профили",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
            backend.Call("profile_delete",J.O("hash",J.S(catalog,"hash"),"id",editing));Reload("whpx");
        })));
        Theme.Row(fields,"",actions,true);Theme.Row(fields,"",hint,true);
        var buttons=Theme.Flow();buttons.Controls.Add(Theme.Button("Выбрать",()=>{if(editing==null){MessageBox.Show(this,"Сначала сохрани новый профиль.");return;}Selected=rows[presets.SelectedIndex];DialogResult=DialogResult.OK;Close();},true));buttons.Controls.Add(Theme.Button("Закрыть",Close));
        fields.AutoScroll=false;
        Theme.AuxiliaryDialog(this,new ScrollSurface(fields),buttons,"Профили запуска","Сохранение меняет каталог. Для VM выбери профиль и сохрани её параметры.");
        presets.SelectedIndexChanged+=(sender,args)=>ShowSelected();
        if(initialCatalog==null)Reload(selected);else ShowCatalog(initialCatalog,selected);
    }
    void Safe(Action action){try{action();}catch(Exception error){MessageBox.Show(this,error.Message,"Профили запуска",MessageBoxButtons.OK,MessageBoxIcon.Warning);}}
    void EnableFields(bool enabled){title.Enabled=cpu.Enabled=options.Enabled=accelerator.Enabled=acceleratorChoices.Enabled=enabled;description.ReadOnly=!enabled;}
    void Reload(string id){ShowCatalog(backend.Call("profile_list",J.O()),id);}
    void ShowCatalog(object value,string id){catalog=value;rows=J.A(J.V(catalog,"profiles")).ToArray();presets.Items.Clear();foreach(var row in rows)presets.Items.Add(J.S(row,"label"));presets.SelectedIndex=Math.Max(0,Array.FindIndex(rows,row=>J.S(row,"id")==id));ShowSelected();}
    void ShowSelected(){if(rows==null||presets.SelectedIndex<0||presets.SelectedIndex>=rows.Length)return;var row=rows[presets.SelectedIndex];editing=J.S(row,"id");title.Text=J.S(row,"label");description.Text=J.S(row,"description");var settings=J.V(row,"settings");cpu.Text=J.S(settings,"cpu");options.Text=J.S(settings,"options");accelerator.SelectedIndex=J.S(settings,"accelerator")=="tcg"?1:0;EnableFields(editing!="auto");hint.Text=editing=="auto"?"«Авто» проверяет обычный WHPX, затем TCG; алгоритм не редактируется.":"Изменения каталога не переписывают параметры существующих VM.";}
}

static class ArgText {
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern IntPtr CommandLineToArgvW(string command,out int count);
    [DllImport("kernel32.dll")]static extern IntPtr LocalFree(IntPtr memory);
    public static string Format(IEnumerable<object> args){return String.Join(" ",args.Select(value=>{string text=Convert.ToString(value);return text.Length==0||text.Any(Char.IsWhiteSpace)||text.Contains("\"")?J.Quote(text):text;}));}
    public static string[] Parse(string command){
        if(command.IndexOf('\0')>=0)throw new InvalidOperationException("Extra args содержит нулевой символ.");
        var normalized=new StringBuilder();bool quoted=false;int slashes=0;
        foreach(char value in command){if(value=='"'&&slashes%2==0)quoted=!quoted;normalized.Append(!quoted&&(value=='\r'||value=='\n')?' ':value);slashes=value=='\\'?slashes+1:0;}
        if(quoted)throw new InvalidOperationException("В Extra args не закрыты двойные кавычки.");
        int count;IntPtr memory=CommandLineToArgvW("qemu.exe "+normalized,out count);
        if(memory==IntPtr.Zero)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try{return Enumerable.Range(1,count-1).Select(index=>Marshal.PtrToStringUni(Marshal.ReadIntPtr(memory,index*IntPtr.Size))).ToArray();}finally{LocalFree(memory);}
    }
}

sealed class ExtraArgsDialog : MotionDialog {
    internal readonly ThemedEditor Editor;public string Value {get{return Editor.Text;}}
    public ExtraArgsDialog(string value){
        Text="Расширенный редактор Extra args";Theme.Form(this,1000,730);
        Editor=Theme.Editor(value);Editor.Font=UiTypography.Points(11F);Editor.AcceptsTab=true;
        var buttons=Theme.Flow();buttons.Dock=DockStyle.Bottom;buttons.Padding=new Padding(20,10,10,0);
        buttons.Controls.Add(Theme.Button("Применить",()=>{try{ArgText.Parse(Editor.Text);DialogResult=DialogResult.OK;Close();}catch(Exception error){MessageBox.Show(this,error.Message,"Аргументы QEMU");}},true));
        buttons.Controls.Add(Theme.Button("Отмена",()=>{DialogResult=DialogResult.Cancel;Close();}));Theme.AuxiliaryDialog(this,Theme.EditorLayout(Editor,"Аргументы запуска","Без имени программы. Пути с пробелами — в двойных кавычках.\r\nПереносы строк разделяют аргументы; команды PowerShell здесь не выполняются.",null),buttons,"Аргументы QEMU","Дополнительные аргументы запуска QEMU.","РЕДАКТОР ПАРАМЕТРОВ");
    }
}

sealed class LaunchSettingsUi {
    readonly MainWindow main;readonly Form owner;readonly PageDeck tabs;readonly Func<Dictionary<string,object>> context;readonly Action ensureVisual;
    ThemedEditor editor;
    string arguments="";
    string ExtraText {
        get{return editor==null?arguments:editor.Text;}
        set{arguments=value;if(editor!=null)editor.Text=value;}
    }
    internal ThemedEditor Extra {get{EnsureArguments();return editor;}}
    internal readonly AdapterList List=new AdapterList();
    internal readonly PageView NetworkPage,ExtraPage,HelpPage;
    internal readonly List<object> Adapters=new List<object>();readonly Label hint=Theme.Label("",10,Theme.Muted);readonly FlowLayoutPanel netPanel=Theme.Flow(true),networkButtons=Theme.Flow();
    Dictionary<string,object> source;string normalizedExtra;bool initialized;string[] warnings=new string[0];
    public LaunchSettingsUi(MainWindow main,Form owner,PageDeck tabs,Func<Dictionary<string,object>> context,Action ensureVisual=null){
        this.main=main;this.owner=owner;this.tabs=tabs;this.context=context;this.ensureVisual=ensureVisual;
        NetworkPage=new PageView("Сеть");ExtraPage=new PageView("Аргументы QEMU");HelpPage=new PageView("Справка QEMU");
        var netTop=Theme.Flow(true);netTop.Dock=DockStyle.None;hint.MaximumSize=new Size(720,0);hint.Margin=new Padding(0,0,0,24);netTop.Controls.Add(hint);
        networkButtons.Dock=DockStyle.None;networkButtons.Padding=new Padding(0,22,0,0);
        networkButtons.Controls.Add(Theme.Button("Добавить адаптер",()=>Safe(Add),true));networkButtons.Controls.Add(Theme.Button("Изменить",()=>Safe(Edit)));networkButtons.Controls.Add(Theme.Button("Удалить",()=>Safe(Remove),false,true));
        networkButtons.Controls.Add(Theme.Button("Проверить сеть",()=>Safe(Preview)));
        var selectionHint=Theme.Label("Выбери строку таблицы для изменения или удаления адаптера.",9,Theme.Muted);
        selectionHint.Dock=DockStyle.None;selectionHint.Margin=new Padding(0,16,0,0);
        List.Dock=DockStyle.None;List.Margin=Padding.Empty;List.Size=new Size(700,List.RowsHeight);
        netPanel.Controls.Add(netTop);netPanel.Controls.Add(List);netPanel.Controls.Add(networkButtons);netPanel.Controls.Add(selectionHint);
        netPanel.Layout+=(s,e)=>{int rowsHeight=List.RowsHeight;if(List.Height!=rowsHeight)List.Height=rowsHeight;};
        netPanel.SizeChanged+=(s,e)=>{
            int width=Math.Max(1,netPanel.ClientSize.Width);
            var max=new Size(width,0);
            if(List.Width==width&&hint.MaximumSize==max)return;
            netPanel.SuspendLayout();
            try{
                if(List.Width!=width)List.Width=width;
                if(hint.MaximumSize!=max)selectionHint.MaximumSize=networkButtons.MaximumSize=hint.MaximumSize=max;
            }finally{netPanel.ResumeLayout(true);}
        };
        NetworkPage.Controls.Add(new ScrollSurface(netPanel));
        List.ConfigureRequested+=(sender,args)=>Safe(Edit);
        tabs.Selecting+=(s,e)=>{if(e.Page==ExtraPage)EnsureArguments();};
        HelpPage.Controls.Add(new LazyHelpPanel(()=>new ExtraHelpView(sample=>Safe(()=>{if(ensureVisual!=null)ensureVisual();var current=ArgText.Parse(ExtraText);ExtraText=ArgText.Format(current.Cast<object>().Concat(sample.Args));tabs.SelectedPage=ExtraPage;}))));
        tabs.Pages.Add(NetworkPage);tabs.Pages.Add(ExtraPage);tabs.Pages.Add(HelpPage);
        tabs.Selecting+=(sender,args)=>{if(args.Page==NetworkPage)try{if(ensureVisual!=null)ensureVisual();context();}catch(Exception error){args.Cancel=true;MessageBox.Show(owner,error.Message,"Сетевые параметры",MessageBoxButtons.OK,MessageBoxIcon.Warning);}};
    }
    void EnsureArguments(){
        if(editor!=null)return;
        editor=Theme.Editor(arguments);
        Extra.Font=UiTypography.Make(12);Extra.AcceptsTab=true;
        var extraButtons=Theme.Flow();
        extraButtons.Controls.Add(Theme.Button("Открыть редактор",()=>Safe(()=>{using(var popup=new ExtraArgsDialog(ExtraText)){if(popup.ShowDialog(owner)==DialogResult.OK)ExtraText=popup.Value;}}),true));
        extraButtons.Controls.Add(Theme.Button("Справка и примеры",()=>tabs.SelectedPage=HelpPage));extraButtons.Controls.Add(Theme.Button("Разобрать аргументы",()=>Safe(()=>{var args=ArgText.Parse(ExtraText);using(var view=new ExtraArgsDialog(String.Join(Environment.NewLine,args.Select((value,index)=>(index+1)+": "+J.Json().Serialize(value))))){view.Text="Аргументы после разбора · только просмотр";view.Editor.ReadOnly=true;view.ShowDialog(owner);}})));
        var extraLayout=(TableLayoutPanel)Theme.EditorLayout(Extra,"Дополнительные аргументы","Укажи только параметры QEMU, без имени программы.\r\nНапример: -device usb-tablet. Путь с пробелами: -D \"C:\\VM Logs\\qemu.log\"",extraButtons);var extraHeading=(FlowLayoutPanel)extraLayout.GetControlFromPosition(0,0);var argsLabel=Theme.Label("Аргументы QEMU",9,Theme.Muted,true);argsLabel.Margin=new Padding(0,16,0,0);extraHeading.Controls.Add(argsLabel);extraLayout.Margin=Padding.Empty;extraLayout.Padding=Padding.Empty;ExtraPage.Controls.Add(extraLayout);extraLayout.BringToFront();
        Theme.FitArguments(ExtraPage);
    }
    void Safe(Action action){try{action();}catch(Exception error){MessageBox.Show(owner,error.Message,"Настройка запуска",MessageBoxButtons.OK,MessageBoxIcon.Warning);}}
    public static Dictionary<string,object> Defaults(){byte[] bytes=Guid.NewGuid().ToByteArray();return J.O("extra_args",new object[0],"network_adapters",new object[]{J.O("id","net0","type","user","model","e1000e","mac","52:54:00:"+String.Join(":",bytes.Take(3).Select(value=>value.ToString("x2"))),"net","10.0.2.0/24")});}
    // The projection is a draft only. No configuration is written until Save.
    public void Load(object data,object preview=null){
        source=new Dictionary<string,object>(J.D(data));initialized=false;normalizedExtra=null;Adapters.Clear();
        ExtraText=ArgText.Format(J.A(J.V(data,"extra_args")));
        try{if(preview!=null&&!J.D(preview).ContainsKey("error"))ApplyProjection(preview);else Normalize(source);}
        catch(Exception error){warnings=new[]{error.Message};Render();}
    }
    void ApplyProjection(object result){
        Adapters.Clear();foreach(object item in J.A(J.V(result,"adapters")))Adapters.Add(J.Json().DeserializeObject(J.Json().Serialize(item)));
        ExtraText=ArgText.Format(J.A(J.V(result,"extra_args")));normalizedExtra=ExtraText;initialized=true;
        warnings=J.A(J.V(result,"warnings")).Select(Convert.ToString).ToArray();Render();
    }
    void Normalize(Dictionary<string,object> data){
        if(initialized&&ExtraText==normalizedExtra)return;
        if(main.Backend==null)throw new InvalidOperationException("Сервис менеджера ещё не подключён.");
        var candidate=new Dictionary<string,object>(data);candidate["extra_args"]=ArgText.Parse(ExtraText);
        if(initialized)candidate["network_adapters"]=Adapters.ToArray();
        else if(source.ContainsKey("network_adapters"))candidate["network_adapters"]=source["network_adapters"];
        else candidate.Remove("network_adapters");
        // Pure local parsing over the existing RPC pipe; never launches QEMU.
        ApplyProjection(main.Backend.Call("network_import",J.O("data",candidate)));
    }
    public Dictionary<string,object> Merge(Dictionary<string,object> data){
        Normalize(data);var result=new Dictionary<string,object>(data);
        result["extra_args"]=ArgText.Parse(ExtraText);result["network_adapters"]=Adapters.ToArray();return result;
    }
    void Render(){
        string nextHint="Постоянные адаптеры применяются при следующем запуске. Пустой список отключает автоматическую сеть.\r\nДля работающей ВМ открой «Стенды → Временная карта». Вне стенда горячее добавление недоступно.";
        if(warnings.Length>0)nextHint+=Environment.NewLine+String.Join(Environment.NewLine,warnings);
        bool hadFocus=List.Focused;
        int previous=List.SelectedIndex;
        var displayed=Adapters.Select(item=>{
            string type=J.S(item,"type","user");
            string mode=type=="user"?"NAT":type=="socket"?(J.S(item,"mode")=="mcast"?"MCAST ":"TCP ")+J.S(item,"mode","ручной"):type.ToUpperInvariant();
            return (object)new AdapterRow(new[]{J.S(item,"id"),mode,J.S(item,"model"),J.S(item,"mac","Авто"),type=="user"?J.S(item,"net","10.0.2.0/24"):type=="tap"?J.S(item,"ifname"):J.S(item,"address")+":"+J.N(item,"port")});
        }).ToArray();
        List.BeginUpdate();
        try{
            if(List.Items.Count==displayed.Length){
                for(int i=0;i<displayed.Length;i++)List.Items[i]=displayed[i];
            }else{
                List.Items.Clear();
                foreach(object row in displayed)List.Items.Add(row);
            }
            int target=displayed.Length==0?-1:Math.Max(0,Math.Min(previous<0?0:previous,displayed.Length-1));
            if(List.SelectedIndex!=target)List.SelectedIndex=target;
        }finally{List.EndUpdate();}
        int rowsHeight=List.RowsHeight;
        if(hint.Text!=nextHint||List.Height!=rowsHeight){
            netPanel.SuspendLayout();
            try{
                if(hint.Text!=nextHint)hint.Text=nextHint;
                if(List.Height!=rowsHeight)List.Height=rowsHeight;
            }finally{netPanel.ResumeLayout(true);}
        }
        if(hadFocus&&!List.Focused&&List.CanFocus)List.Focus();
    }
    void Add(){
        if(ensureVisual!=null)ensureVisual();context();
        string id;int index=0;var extra=ArgText.Parse(ExtraText);do{id="net"+index++;}while(Adapters.Any(row=>J.S(row,"id")==id)||extra.Any(arg=>Regex.IsMatch(arg,@"(?:^|,)id="+Regex.Escape(id)+@"(?:,|$)")));
        byte[] bytes=Guid.NewGuid().ToByteArray();var data=J.O("id",id,"type","user","model","virtio-net-pci","mac","52:54:00:"+String.Join(":",bytes.Take(3).Select(value=>value.ToString("x2"))),"net","10.0."+(index+1)+".0/24");
        using(var dialog=new NetworkAdapterDialog(data)){if(dialog.ShowDialog(owner)==DialogResult.OK){Adapters.Add(dialog.Value);Render();}}
    }
    void Edit(){if(List.SelectedIndex<0)return;int index=List.SelectedIndex;using(var dialog=new NetworkAdapterDialog(Adapters[index])){if(dialog.ShowDialog(owner)==DialogResult.OK){Adapters[index]=dialog.Value;Render();}}}
    void Remove(){if(List.SelectedIndex<0)return;Adapters.RemoveAt(List.SelectedIndex);Render();}
    void Preview(){
        if(ensureVisual!=null)ensureVisual();var data=context();if(main.Backend==null)return;
        main.Read("Проверяю сетевые параметры…",()=>main.Backend.Call("network_validate",J.O("data",data)),result=>{if(owner.IsDisposed)return;using(var view=new ExtraArgsDialog(ArgText.Format(J.A(J.V(result,"args"))))){view.Text="Сеть и Extra args · только просмотр";view.Editor.ReadOnly=true;view.ShowDialog(owner);}},null,"network-validate/"+J.Json().Serialize(data));
    }
}

sealed class NetworkAdapterDialog : MotionDialog {
    readonly Dictionary<string,object> original;readonly FieldInput identifier,mac,network,dhcp,address,ifname,backend,backendOptions,deviceOptions;readonly ThemedEditor forwards;readonly ThemedSelector model;
    readonly ThemedSelector mode=Theme.Combo("NAT · Интернет и проброс портов","TCP · слушать соединение VM","TCP · подключиться к VM","TAP · существующий адаптер Windows","Другой backend · вручную","MCAST · общая сеть VM");
    readonly CheckBox restrict=new CheckBox{Text="Изоляция NAT: ограничить исходящие соединения",AutoSize=true,ForeColor=Theme.Text};readonly NumberInput port;readonly FieldInput localaddr;
    public object Value {get;private set;}
    public NetworkAdapterDialog(object data){
        original=new Dictionary<string,object>(J.D(data));localaddr=Theme.Input(J.S(data,"localaddr"));Text="Сетевой адаптер";Theme.Form(this,884,880);
        identifier=Theme.Input(J.S(data,"id"));model=Theme.Combo("e1000e","virtio-net-pci","e1000","rtl8139");model.DropDownStyle=ComboBoxStyle.DropDown;model.Text=J.S(data,"model","virtio-net-pci");mac=Theme.Input(J.S(data,"mac"));network=Theme.Input(J.S(data,"net"));dhcp=Theme.Input(J.S(data,"dhcpstart"));
        address=Theme.Input(J.S(data,"address","127.0.0.1"));port=Theme.Number(J.N(data,"port",1234),1,65535);ifname=Theme.Input(J.S(data,"ifname"));backend=Theme.Input(J.S(data,"type","user"));
        backendOptions=Theme.Input(J.S(data,"backend_options"));deviceOptions=Theme.Input(J.S(data,"device_options"));forwards=Theme.Editor(String.Join(Environment.NewLine,J.A(J.V(data,"hostfwd")).Select(Convert.ToString)));forwards.Height=90;forwards.Font=UiTypography.Points(10F);restrict.Checked=J.B(data,"restrict");
        model.AccessibleName="Модель NIC";mac.Placeholder="Автоматически";
        var connectionChoices=new ChoiceStrip(3,"NAT","TCP · слушать","TCP · подключиться","TAP","Другой backend","MCAST");connectionChoices.Bind(mode);
        var fields=Theme.Fields();Theme.Row(fields,"ID сети",identifier);Theme.Row(fields,"Подключение",connectionChoices,true);Theme.Row(fields,"Модель NIC",model);Theme.Row(fields,"MAC (пусто — авто)",mac);
        var natFields=new[]{Theme.Row(fields,"Подсеть NAT / CIDR",network),Theme.Row(fields,"DHCP начинается с",dhcp),Theme.Row(fields,"",restrict),Theme.Row(fields,"Проброс портов NAT",forwards,true)};
        var tcpFields=new[]{Theme.Row(fields,"Узел TCP / группа MCAST (239.x.x.x)",address),Theme.Row(fields,"Порт TCP / UDP",port)};var tapField=Theme.Row(fields,"Имя TAP Windows",ifname,true);var customField=Theme.Row(fields,"Тип ручного backend",backend,true);var localField=Theme.Row(fields,"IPv4 интерфейса хоста MCAST (пусто — автоматически)",localaddr,true);
        Theme.Row(fields,"Доп. опции netdev",backendOptions);Theme.Row(fields,"Доп. свойства NIC",deviceOptions);
        Theme.Row(fields,"",Theme.Label("Модели: virtio-net-pci, e1000, e1000e, rtl8139.\r\nVirtio требует драйвер гостевой ОС.\r\nПроброс: tcp:127.0.0.1:2222-:22 — по одному правилу в строке.\r\nTAP требует уже установленного драйвера и адаптера.",9,Theme.Muted));
        string type=J.S(data,"type","user");mode.SelectedIndex=type=="user"?0:type=="socket"&&J.S(data,"mode")=="listen"?1:type=="socket"&&J.S(data,"mode")=="connect"?2:type=="tap"?3:type=="socket"&&J.S(data,"mode")=="mcast"?5:4;
        Action selectFields=()=>{bool user=mode.SelectedIndex==0,tcp=mode.SelectedIndex==1||mode.SelectedIndex==2||mode.SelectedIndex==5;fields.SuspendLayout();foreach(var field in natFields)field.Visible=user;foreach(var field in tcpFields)field.Visible=tcp;localField.Visible=mode.SelectedIndex==5;tapField.Visible=mode.SelectedIndex==3;customField.Visible=mode.SelectedIndex==4;fields.ResumeLayout();};mode.SelectedIndexChanged+=(sender,args)=>selectFields();selectFields();
        var buttons=Theme.Flow();buttons.Controls.Add(Theme.Button("Применить",Save,true));buttons.Controls.Add(Theme.Button("Отмена",()=>{DialogResult=DialogResult.Cancel;Close();}));Theme.StyleAuxiliary(fields);Theme.StyleAuxiliary(buttons);Theme.Dialog(this,fields,buttons,"Сетевой адаптер",J.S(data,"id")+" · подключение, адресация и проброс портов","СЕТЕВОЙ АДАПТЕР");foreach(var header in Controls.OfType<ReferenceHeader>())header.Compact("NETWORK",37);
    }
    void Save(){
        if(!Regex.IsMatch(identifier.Text.Trim(),@"^[A-Za-z_][A-Za-z0-9_.-]{0,63}$")||!Regex.IsMatch(model.Text.Trim(),@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,79}$")){MessageBox.Show(this,"Проверь ID и модель адаптера.");return;}
        var data=new Dictionary<string,object>(original);data["id"]=identifier.Text.Trim();data["model"]=model.Text.Trim();data["mac"]=mac.Text.Trim();data["type"]=mode.SelectedIndex==0?"user":mode.SelectedIndex==1||mode.SelectedIndex==2||mode.SelectedIndex==5?"socket":mode.SelectedIndex==3?"tap":backend.Text.Trim();
        data["mode"]=mode.SelectedIndex==1?"listen":mode.SelectedIndex==2?"connect":mode.SelectedIndex==5?"mcast":"custom";data["localaddr"]=localaddr.Text.Trim();data["net"]=network.Text.Trim();data["dhcpstart"]=dhcp.Text.Trim();data["restrict"]=restrict.Checked;data["hostfwd"]=forwards.Lines.Where(line=>!String.IsNullOrWhiteSpace(line)).Select(line=>line.Trim()).ToArray();
        data["address"]=address.Text.Trim();data["port"]=(int)port.Value;data["ifname"]=ifname.Text.Trim();data["backend_options"]=backendOptions.Text.Trim();data["device_options"]=deviceOptions.Text.Trim();Value=data;DialogResult=DialogResult.OK;Close();
    }
}

sealed class ExtraExample {public string Name;public object[] Args;public override string ToString(){return Name;}}
sealed class ExtraTopic {public string Title,Body;public ExtraExample[] Examples;public override string ToString(){return Title;}}

sealed class ExtraHelpView : UserControl {
    readonly ThemedList topics=Theme.ListBox(9);
    readonly FieldInput search=Theme.Input();readonly ThemedEditor body=Theme.Editor();
    readonly ThemedSelector examples=Theme.Combo();readonly List<ExtraTopic> all=Content();readonly Action<ExtraExample> insert;
    readonly Label articleTitle=Theme.Label("",19,null,true),exampleCaption=Theme.Label("Пример для вставки",9,Theme.Muted);
    readonly Button insertButton,copyButton;
    public ExtraHelpView(Action<ExtraExample> insert){
        this.insert=insert;Dock=DockStyle.Fill;BackColor=Theme.Bg;Padding=Theme.ContentInset;topics.ItemHeight=44;topics.Font=UiTypography.Make(9.5F,500);
        body.BackColor=Theme.Bg;body.BorderVisible=false;body.ReadOnly=true;body.Font=UiTypography.Points(10F);body.Padding=new Padding(0,12,10,8);
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,Margin=Padding.Empty};layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,254));layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        var left=new Panel{Dock=DockStyle.Fill,Padding=new Padding(0,0,25,0),Margin=Padding.Empty};
        var find=new TableLayoutPanel{Dock=DockStyle.Top,ColumnCount=1,RowCount=2,Height=86,Padding=Padding.Empty};find.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        var hint=Theme.Label("Поиск по справке",9,Theme.Muted);hint.Margin=new Padding(0,0,0,8);find.Controls.Add(hint,0,0);
        search.SearchIcon=true;search.Placeholder="Параметр или тема…";search.Dock=DockStyle.Top;search.Margin=Padding.Empty;find.Controls.Add(search,0,1);left.Controls.Add(topics);left.Controls.Add(find);
        var right=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,Padding=Padding.Empty,Margin=Padding.Empty};right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));right.RowStyles.Add(new RowStyle(SizeType.Percent,100));right.RowStyles.Add(new RowStyle(SizeType.Absolute,180));
        articleTitle.Dock=DockStyle.Fill;articleTitle.Margin=new Padding(0,0,0,4);right.Controls.Add(articleTitle,0,0);body.Margin=Padding.Empty;right.Controls.Add(body,0,1);
        var sample=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,AutoSize=false,
            Padding=new Padding(0,16,0,0),BackColor=Theme.Bg,Margin=new Padding(0,18,0,0)};
        sample.Paint+=(s,e)=>{using(var pen=new Pen(Theme.Line))e.Graphics.DrawLine(pen,0,0,sample.Width,0);};
        sample.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        sample.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        sample.RowStyles.Add(new RowStyle(SizeType.Absolute,56));sample.RowStyles.Add(new RowStyle(SizeType.Absolute,55));
        exampleCaption.Margin=new Padding(0,0,0,8);sample.Controls.Add(exampleCaption,0,0);
        examples.Dock=DockStyle.Top;examples.Margin=new Padding(0,0,0,16);sample.Controls.Add(examples,0,1);
        var buttons=Theme.Flow();buttons.AutoSizeMode=AutoSizeMode.GrowAndShrink;buttons.Dock=DockStyle.Top;buttons.Margin=Padding.Empty;
        insertButton=Theme.Button("Вставить пример",()=>{var example=examples.SelectedItem as ExtraExample;if(example!=null)this.insert(example);},true);buttons.Controls.Add(insertButton);
        copyButton=Theme.Button("Копировать",()=>{var example=examples.SelectedItem as ExtraExample;if(example!=null)Clipboard.SetText(ArgText.Format(example.Args));});buttons.Controls.Add(copyButton);
        insertButton.Margin=copyButton.Margin=new Padding(0,0,8,8);
        buttons.Controls.Add(Theme.Button("Документация QEMU",()=>System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://www.qemu.org/docs/master/system/invocation.html"){UseShellExecute=true})));sample.Controls.Add(buttons,0,2);right.Controls.Add(sample,0,2);
        layout.Controls.Add(left,0,0);layout.Controls.Add(right,1,0);Controls.Add(layout);
        right.Resize+=(sender,args)=>{
            int width=Math.Max(1,right.ClientSize.Width),inner=Math.Max(1,width-sample.Padding.Horizontal);
            articleTitle.MaximumSize=new Size(width,0);
            buttons.MaximumSize=new Size(inner,0);exampleCaption.MaximumSize=new Size(inner,0);
            int actionHeight=buttons.GetPreferredSize(new Size(inner,0)).Height;
            int rowHeight=examples.Height+examples.Margin.Vertical;
            sample.RowStyles[1].Height=rowHeight;
            sample.RowStyles[2].Height=actionHeight;
            right.RowStyles[2].Height=sample.Margin.Vertical+sample.Padding.Vertical+
                exampleCaption.GetPreferredSize(new Size(inner,0)).Height+exampleCaption.Margin.Vertical+rowHeight+actionHeight;
        };
        search.TextChanged+=(sender,args)=>Filter();topics.SelectedIndexChanged+=(sender,args)=>ShowTopic();Filter();
    }
    void Filter(){topics.Items.Clear();foreach(var item in all)if((item.Title+" "+item.Body+" "+String.Join(" ",item.Examples.Select(example=>ArgText.Format(example.Args)))).IndexOf(search.Text,StringComparison.OrdinalIgnoreCase)>=0)topics.Items.Add(item);if(topics.Items.Count>0)topics.SelectedIndex=0;else{articleTitle.Text="Ничего не найдено";body.Text="Попробуй имя параметра, например hostfwd или usb.";examples.Items.Clear();UpdateExamples();}}
    void UpdateExamples(){bool available=examples.Items.Count>0;examples.Enabled=insertButton.Enabled=copyButton.Enabled=available;exampleCaption.Text=available?"Пример для вставки":"В этой теме нет готовых примеров";}
    void ShowTopic(){var topic=topics.SelectedItem as ExtraTopic;if(topic==null)return;articleTitle.Text=topic.Title;body.Text=topic.Body.Replace("\r\n","\n").Replace("\n",Environment.NewLine);examples.Items.Clear();foreach(var example in topic.Examples)examples.Items.Add(example);if(examples.Items.Count>0)examples.SelectedIndex=0;UpdateExamples();}
    static ExtraExample E(string name,params object[] args){return new ExtraExample{Name=name,Args=args};}
    static ExtraTopic T(string title,string body,params ExtraExample[] examples){return new ExtraTopic{Title=title,Body=body,Examples=examples};}
    static List<ExtraTopic> Content(){return new List<ExtraTopic>{
        T("Начало и формат",@"Extra args — список дополнительных аргументов, передаваемых прямо в QEMU. Это не PowerShell и не CMD: команды, переменные и перенаправления здесь не исполняются. Не вставляй qemu-system-x86_64.exe в начало.

Пиши флаг и его значение через пробел. Можно переносить строку между аргументами. Путь с пробелами заключай в двойные кавычки. Одинарные кавычки не группируют текст. Кнопка «Разобрать аргументы» показывает точные границы значений. Пустой аргумент записывается как """". Кавычка внутри значения экранируется обратной косой чертой; для сложных случаев доступна вкладка JSON.

«Вставить пример» добавляет аргументы в поле и ничего не запускает. Перед вставкой проверь повторяющиеся устройства, пути и ID. Изменения применяются при следующем запуске VM; редактирование работающей машины не перенастраивает её на лету.

Источники: локальная справка QEMU 11.1.1 и документация QEMU. Набор доступных возможностей зависит от сборки и гостевой ОС.",E("USB-планшет","-device","usb-tablet")),
        T("Что уже задаёт менеджер",@"Имя VM и QMP, ускорение и CPU, RAM, ядра, основной диск/ISO, источник загрузки, видеокарта и разрешение уже формируются менеджером. Меняй их в основных полях.

Свой -qmp запрещён: менеджер проверяет имя машины перед командами управления. -accel, -cpu, -readconfig и accel= в -machine конфликтуют с профилем. -name, -m, -smp, -boot, -cdrom и повторная видеокарта способны переопределить поля или создать конфликт: не дублируй их без понимания итоговой команды.

Параметры -daemonize, -pidfile, -incoming, -loadvm, -nographic, -serial stdio и -monitor stdio не подходят обычному запуску из GUI: они могут нарушить наблюдение за процессом, изменить способ загрузки либо потребовать терминал. Для снимков используй окно снимков; для вывода — живые логи и файловые журналы.

Чтобы убрать автоматическую сеть, удали все адаптеры на вкладке «Сеть». Сохраняй с резервной копией и проверяй журнал QEMU после запуска."),
        T("NAT и несколько NIC",@"Проще настроить NAT на вкладке «Сеть»: тип user, модель, MAC, подсеть и DHCP. Для новых VM создаётся один адаптер; можно добавить ещё или удалить все. Каждому backend нужен уникальный ID. Устройство NIC подключается к нему через netdev=тот_же_ID.

Две VM с отдельными user-backend не становятся одной общей локальной сетью только потому, что используют одинаковую подсеть. Для лабораторной связи между процессами QEMU выбери TCP-сеть. Если добавляешь несколько NAT в одну VM, используй разные подсети, чтобы упростить маршрутизацию гостя.

При открытии параметров и после изменения Extra args распознанные пары -netdev/-device автоматически попадают в редактируемый список на вкладке «Сеть». Непонятные параметры остаются в Extra args с пояснением; они не удаляются. До сохранения всё можно отменить. Сетевые аргументы из справки используй либо вручную с уникальными ID, либо через форму адаптеров — не дублируй одну сеть в обоих местах.",E("Дополнительный NAT вручную","-netdev","user,id=extra_nat,net=10.40.0.0/24","-device","e1000,netdev=extra_nat")),
        T("Проброс портов hostfwd",@"В форме NAT добавляй по одному правилу в строке. Пример tcp:127.0.0.1:2222-:22 направляет TCP-подключение к localhost:2222 на SSH-порт 22 гостя. Сервис должен работать внутри гостевой ОС, а её firewall должен разрешать соединение.

127.0.0.1 ограничивает доступ текущим компьютером. Адрес 0.0.0.0 привязывает порт ко всем IPv4-интерфейсам хоста — это уже доступ из внешней сети при разрешении firewall. Порты 1–65535; один и тот же локальный порт нельзя занять двумя одинаковыми правилами или процессами. Адрес гостя после дефиса можно указать явно, иначе используется стандартный адрес QEMU.

Если получаешь bind/permission denied, проверь другой локальный порт: Windows может резервировать диапазоны даже без видимого слушающего процесса. Автовыбор QMP не меняет твои hostfwd-правила.",E("NAT с SSH и HTTP","-netdev","user,id=forwarded,hostfwd=tcp:127.0.0.1:2222-:22,hostfwd=tcp:127.0.0.1:8088-:80","-device","virtio-net-pci,netdev=forwarded")),
        T("TCP-сеть между VM",@"Одна VM слушает выбранный адрес/порт, другая подключается к нему. Сначала запускай слушающую машину. В форме адаптера используй одинаковый порт на обеих сторонах и разные ID внутри каждой VM. ID не обязан совпадать между разными процессами.

Socket-backend передаёт Ethernet-кадры, а не предоставляет NAT или DHCP. Назначь гостям адреса одной лабораторной подсети самостоятельно либо подними DHCP внутри лаборатории. Для машин на одном компьютере подходит 127.0.0.1. Для разных хостов нужны доступный адрес, firewall и доверенная сеть; сам socket-backend не добавляет шифрование.

Если подключающаяся VM завершается с ошибкой соединения, проверь, что первая уже слушает и что порт свободен. Это отдельный порт лаборатории, а не QMP.",E("Сторона, которая слушает","-netdev","socket,id=lab_a,listen=127.0.0.1:1234","-device","e1000,netdev=lab_a"),E("Подключающаяся сторона","-netdev","socket,id=lab_b,connect=127.0.0.1:1234","-device","e1000,netdev=lab_b")),
        T("MCAST · общая сеть VM",@"MCAST объединяет адаптеры через общую UDP multicast-группу и порт. На вкладке «Сеть» выбери MCAST, укажи группу 239.x.x.x, порт и при необходимости IPv4 интерфейса хоста. В стенде: «Соединения и порядок» → «Добавить MCAST», по одному адаптеру каждой VM (минимум две машины). Слушатель и обязательный порядок TCP не нужны.

Для Интернета оставь второй адаптер NAT. IP и DHCP внутри гостей настраиваются отдельно. Совпадающие группа и порт объединяют сети, в том числе между стендами. Multicast не шифруется и не гарантирует изоляцию. Firewall и выбранный интерфейс влияют на обмен.

Некоторые Windows-сборки QEMU отвергают multicast bind. Перед запуском QemuM проверяет backend на отдельном paused TCG-процессе без дисков; при отказе гостевая VM не запускается. Используй TCP-связи или совместимую сборку QEMU. Успешная проверка не доказывает доставку пакетов и готовность гостевой ОС.",E("Multicast вручную","-netdev","socket,id=lab_mcast,mcast=239.192.50.1:23456","-device","e1000e,netdev=lab_mcast")),
        T("TAP и ручной backend",@"TAP подключает гостя к существующему виртуальному интерфейсу хоста. На Windows нужны подходящий установленный драйвер, созданный адаптер и иногда дополнительные права. Менеджер не устанавливает драйвер и не создаёт мост Windows. Укажи имя существующего TAP в форме; IP, bridge и маршруты хоста настраиваются отдельно.

Для необычных backend выбери ручной тип и дополнительные опции. Поддержка bridge, vhost-user, multicast, stream и других вариантов зависит от ОС и сборки QEMU. Linux-примеры с /dev/net/tun, br0, vhost=on или sudo не переносить на Windows буквально.

Дополнительные опции записываются через запятую в формате ключ=значение. Не дублируй id, netdev, mac и поля, уже заполненные в форме. Запятая внутри значения экранируется удвоением. Распознанные старые TAP со сценариями не импортируются автоматически и остаются в Extra args.",E("Существующий TAP","-netdev","tap,id=tap_lab,ifname=MyTap,script=no,downscript=no","-device","e1000,netdev=tap_lab")),
        T("Модель NIC и MAC",@"virtio-net-pci — паравиртуальный сетевой адаптер; гостевой Windows обычно нужен отдельный драйвер virtio. e1000/e1000e эмулируют Intel и часто удобны при установке ОС. rtl8139 полезен для некоторых старых гостей. Поддержка модели зависит от гостя и машины QEMU.

MAC задаётся шестью шестнадцатеричными октетами через двоеточие. Новые адаптеры получают отдельный MAC; поле можно очистить для выбора QEMU. Не повторяй MAC внутри одной VM и избегай дублей в общей лабораторной сети. Менеджер не меняет MAC других VM автоматически.

Дополнительные свойства NIC, например bootindex или адрес PCI, доступны в форме адаптера. Не задавай вручную bus/addr, пока не знаешь топологию: занятый адрес PCI остановит запуск.",E("Ручной NIC с MAC","-netdev","user,id=manual_mac","-device","e1000,netdev=manual_mac,mac=52:54:00:21:43:65")),
        T("USB и указатель",@"USB-контроллер и устройство — разные сущности. usb-tablet обычно удобнее относительной USB-мыши: гостевая ОС получает абсолютные координаты. Для usb-kbd нужен поддерживаемый контроллер USB. Не добавляй второй контроллер с уже занятым ID.

Проброс настоящего USB-устройства зависит от Windows, драйверов, сборки и доступа к устройству. Пример с виртуальным планшетом не пробрасывает физическую мышь. Если QEMU сообщает, что шина usb.0 отсутствует, сначала добавь виртуальный контроллер.",E("Контроллер xHCI и планшет","-device","qemu-xhci,id=usb_extra","-device","usb-tablet,bus=usb_extra.0")),
        T("Звук",@"Аудиоконтроллер виден гостевой ОС; audiodev выбирает backend вывода на хосте. Возможные backend зависят от сборки. Для обычной Windows-среды сначала проверь доступные варианты через справку самой QEMU, а не копируй Linux-специфичный alsa/pa.

intel-hda вместе с hda-duplex — распространённая комбинация контроллера и кодека. В госте нужен драйвер. Существующий звук в Extra args сначала проверь: повторный контроллер или кодек не заменяет старый автоматически.",E("Виртуальный HDA-контроллер","-device","intel-hda,id=hda_extra","-device","hda-duplex,bus=hda_extra.0")),
        T("Экран и буфер обмена",@"Модель видео и разрешение настраиваются в основных параметрах. -display выбирает окно хоста, а не драйвер видеокарты гостя. Наличие gtk/sdl, OpenGL и clipboard зависит от сборки QEMU. Один -display в Extra args заменяет окно SDL по умолчанию. Не добавляй второй -display или -vga.

Буфер обмена через qemu-vdagent требует устройства virtio-serial и работающего агента в гостевой системе. Не все режимы экрана поддерживают одинаковые функции. Изменение аргументов само по себе агент в гостя не устанавливает. Поддержка 3D также зависит от backend, драйвера и гостя.",E("Окно SDL без OpenGL","-display","sdl,gl=off")),
        T("Буфер и клавиши Windows",@"Пример включает окно GTK, общий буфер обмена через qemu-vdagent и USB-планшет для абсолютных координат мыши. Он не пробрасывает физическую мышь. GTK и clipboard должны поддерживаться сборкой QEMU.

В Linux-госте нужен установленный и работающий spice-vdagent в графической сессии; поведение зависит от рабочего стола и X11/Wayland. В Windows-госте нужны совместимые virtio-serial драйвер и SPICE vdagent. Одни аргументы QEMU агент не устанавливают. Проверь копирование обычного текста в обе стороны.

Чтобы сочетания клавиш Windows оставались на хосте, отпусти захват ввода в окне GTK: Ctrl+Alt+G переключает захват клавиатуры и мыши. Для отключения захвата при наведении можно добавить grab-on-hover=off к gtk,clipboard=on. Опция mouse=off отключает передачу мыши через vdagent; она не управляет захватом клавиатуры. Зарезервированные сочетания хоста могут не передаваться гостю.

Перед вставкой проверь, нет ли уже usb-tablet, virtio-serial-pci, chardev с ID vdagent или порта com.redhat.spice.0. Не добавляй их повторно. Если -display уже указан, замени его: в конфигурации должен остаться один. Изменения применятся при следующем запуске VM.

Документация клавиш: https://www.qemu.org/docs/master/system/keys.html",E("GTK · буфер обмена и USB-планшет","-usb","-device","usb-tablet","-device","virtio-serial-pci","-chardev","qemu-vdagent,id=vdagent,clipboard=on,mouse=off","-device","virtserialport,chardev=vdagent,name=com.redhat.spice.0","-display","gtk,clipboard=on")),
        T("Serial и текстовый вывод",@"Живые логи показывают stdout/stderr QEMU и события менеджера. Чтобы увидеть текст гостевого ядра через serial, настрой соответствующую консоль внутри гостя и направь виртуальный serial в файл. Без настройки гостя файл может оставаться пустым.

stdio не является удобным выбором в GUI: отдельного терминала нет. Используй файл и заранее существующую папку. Путь из примера замени своим. Serial-консоль может содержать команды и сведения из гостевой ОС; выбирай место хранения осознанно.",E("Serial в файл","-serial",@"file:C:\VM Logs\serial.log")),
        T("Диагностика QEMU",@"-D задаёт файл диагностического журнала, а -d выбирает категории. Это другой поток по отношению к обычным живым логам. Некоторые режимы, например in_asm или cpu, создают очень большой объём данных и замедляют эмуляцию — включай их для конкретной проверки.

guest_errors и unimp помогают искать неподдержанные обращения гостя. Доступные категории определяются сборкой. Папка для файла должна существовать; используй отдельный журнал каждой VM, чтобы не смешивать записи. -D не перенаправляет экран гостя в текст.",E("Журнал ошибок гостя","-d","guest_errors,unimp","-D",@"C:\VM Logs\debug.log")),
        T("Дополнительные диски",@"Основной диск и ISO задаются в полях менеджера. Для второго диска можно использовать -drive с явным format=qcow2/raw и отдельным ID. Укажи правильный формат существующего файла. При записи один образ не должен одновременно открываться несколькими VM.

Менеджер учитывает распознаваемые дополнительные носители в проверках снимков и удаления; их shared/backing-зависимости проверяются прежней логикой. Не добавляй один и тот же основной диск ещё раз. Снимки дисков не включают RAM. Параметр readonly=on предназначен для подключения существующего образа только для чтения.

Внутри значения -drive запятые разделяют опции, поэтому запятую в имени файла нужно удвоить. Двойные кавычки вокруг всего аргумента сохраняют пробелы при разборе Windows, но сами по себе не экранируют запятую QEMU.",E("Второй диск только для чтения","-drive",@"file=C:\VM Disks\reference.qcow2,format=qcow2,if=virtio,readonly=on")),
        T("UEFI и прошивки",@"Некоторые гостевые ОС требуют UEFI/OVMF и отдельного файла переменных NVRAM. Эти файлы зависят от установленной сборки и архитектуры. Нельзя подставить произвольный ISO вместо прошивки.

Файл кода прошивки обычно подключают только для чтения, а файл переменных делают отдельным для каждой VM. Не используй одну записываемую NVRAM несколькими машинами. Изменение схемы BIOS/UEFI может сделать уже установленную ОС незагружаемой: сначала проверь её текущий режим и резервные копии.

Параметры -bios и -drive if=pflash доступны через Extra args; конкретные пути, формат и совместимость нужно сверять с твоей сборкой. Готового примера с вымышленными файлами здесь нет."),
        T("Память, CPU и профиль",@"Количество RAM и ядер меняй в основных полях. WHPX/Авто/TCG управляют -accel и моделью CPU. Перед реальной загрузкой менеджер проверяет выбранный ускоритель на отдельном процессе без твоих дисков.

NUMA, huge pages, hotplug RAM, -object memory-backend-* и нестандартные machine-параметры требуют согласованной конфигурации. Linux-флаги KVM и /dev/kvm не подходят WHPX в Windows. Справка описывает возможности QEMU, а не гарантирует, что любая комбинация работает с текущим ускорением.

Если нужно изменить поддерживаемую модель CPU, сначала расширь профиль осознанно; простая вставка -cpu в Extra args блокируется, чтобы два источника не задавали противоречащие значения."),
        T("Общие каталоги и сервисы",@"NAT с hostfwd удобен для доступа к SSH/HTTP гостя. Это не общий каталог, а сетевой сервис: сервер и права доступа настраиваются в самой гостевой ОС.

Примеры -virtfs, 9p, virtio-fs и SMB из Linux-документации могут требовать отсутствующих backend, отдельного демона или Samba на хосте. Менеджер не устанавливает эти службы. Начинай с сервисов гостевой ОС и проверенного перенаправления localhost.

Если подключаешь каталог хоста через поддерживаемый backend, учитывай, что guest получает доступ к указанным данным. Выбирай отдельную папку для лаборатории и режим чтения, когда он подходит задаче."),
        T("Порядок, ID и ошибки",@"ID связывают backend и устройства: netdev, audiodev, chardev, drive, bus. Имя должно быть уникальным среди объектов соответствующего типа. Порядок некоторых определений важен: обычно сначала backend/контроллер, затем использующее его устройство.

Ошибка «Duplicate ID» — ищи повтор в форме сети и Extra args. «No bus found» — не хватает контроллера или неверное имя шины. «Property not found» — опция не поддерживается выбранной моделью. «Could not open» — проверь путь, права и использование файла. «Failed to bind» — проверь порт и адрес хоста.

Если новый аргумент мешает старту, открой параметры, убери последнее изменение и сохрани. Перед сохранением менеджер делает копию конфигурации. Отмена формы ничего не записывает. При работе с незнакомой опцией используй временную VM или копию диска; не пытайся исправить занятый диск удалением его файлов."),
        T("Ссылки и версии",@"Эта справка встроена и работает без интернета. Кнопка документации открывает первичный источник QEMU в браузере только по твоему нажатию.

QEMU: https://www.qemu.org/docs/master/system/invocation.html
Сеть: https://www.qemu.org/docs/master/system/devices/net.html
Правила кавычек Windows: https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-commandlinetoargvw

Состав параметров проверен по локальной справке QEMU 11.1.1. Документация master может описывать более новую версию. Установка менеджера использует существующий QEMU либо закреплённую сборку; автоматического обновления зависимостей нет. Если пример не принимается, смотри журнал, версию QEMU и доступные устройства/backend.")
    };}
}

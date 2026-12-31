namespace LocalRedact;

internal sealed class ModelDialog : Form
{
    private readonly ComboBox server=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=150};
    private readonly TextBox model=new(){Width=245,PlaceholderText="Идентификатор модели"};
    private readonly ComboBox openCodeModels=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=400};
    private readonly TextBox address=new(){Text="http://127.0.0.1:4096",Width=245,AccessibleName="Адрес локального OpenCode"};
    private readonly TextBox username=new(){Text="opencode",Width=110,AccessibleName="Пользователь локального OpenCode"};
    private readonly TextBox password=new(){UseSystemPasswordChar=true,Width=180,PlaceholderText="Пароль локального сервера",AccessibleName="Пароль локального OpenCode",MaxLength=4096};
    private readonly TextBox sample=Ui.Editor();
    private readonly CheckedListBox values=new(){Dock=DockStyle.Fill,CheckOnClick=true,IntegralHeight=false};
    private readonly Button run=Ui.Button("Найти значения"),add=Ui.Button("Добавить выбранное"),connect=Ui.Button("Подключиться"),stop=Ui.Button("Отменить анализ");
    private readonly Label status=Ui.Status(),description=Ui.Label("");
    private readonly CheckBox acknowledge=new(){Text="Передать этот текст выбранной модели через OpenCode",AutoSize=true};
    private readonly FlowLayoutPanel openCodeControls;
    private CancellationTokenSource? request;
    private Task active=Task.CompletedTask;
    private bool connected,closing,readyToClose;
    private string? cleanupNotice;
    public string[] Values {get;private set;}=[];
    private bool OpenCode=>server.SelectedIndex==2;
    public ModelDialog()
    {
        Text="ИИ-помощник";ClientSize=new(740,660);MinimumSize=new(640,560);StartPosition=FormStartPosition.CenterParent;
        var layout=Ui.Grid(1,9);layout.Padding=new(12);
        for(int i=0;i<9;i++)layout.RowStyles.Add(new RowStyle(i is 3 or 7?SizeType.Percent:SizeType.AutoSize,i is 3 or 7?50:0));
        description.MaximumSize=new(680,0);layout.Controls.Add(description,0,0);
        server.Items.AddRange(["LM Studio","Ollama","OpenCode 1.18.21"]);server.SelectedIndex=0;layout.Controls.Add(Ui.Flow(server,model),0,1);
        openCodeControls=Ui.Flow(Ui.Label("Адрес OpenCode"),address,connect,Ui.Label("Пользователь"),username,password,openCodeModels);
        layout.Controls.Add(openCodeControls,0,2);sample.AccessibleName="Фрагмент для анализа";layout.Controls.Add(sample,0,3);layout.Controls.Add(acknowledge,0,4);
        layout.Controls.Add(Ui.Flow(run,stop),0,5);status.MaximumSize=new(680,0);layout.Controls.Add(status,0,6);layout.Controls.Add(values,0,7);
        var close=Ui.Button("Закрыть",Close);layout.Controls.Add(Ui.Flow(add,close),0,8);Controls.Add(layout);CancelButton=close;
        run.Click+=(_,_)=>Start(FindValues);connect.Click+=(_,_)=>Start(Connect);stop.Click+=(_,_)=>{request?.Cancel();status.Text="Остановка анализа и удаление собственного сеанса…";stop.Enabled=false;};
        server.SelectedIndexChanged+=(_,_)=>{ClearValues();RefreshMode();};
        sample.TextChanged+=(_,_)=>{ClearValues();acknowledge.Checked=false;};
        model.TextChanged+=(_,_)=>ClearValues();openCodeModels.SelectedIndexChanged+=(_,_)=>{ClearValues();acknowledge.Checked=false;};
        foreach(var box in new[]{address,username,password})box.TextChanged+=(_,_)=>{connected=false;openCodeModels.Items.Clear();ClearValues();acknowledge.Checked=false;RefreshButtons();};
        acknowledge.CheckedChanged+=(_,_)=>RefreshButtons();
        values.ItemCheck+=(_,args)=>{int count=values.CheckedItems.Count;if(args.CurrentValue!=CheckState.Checked&&args.NewValue==CheckState.Checked)count++;if(args.CurrentValue==CheckState.Checked&&args.NewValue!=CheckState.Checked)count--;add.Enabled=request is null&&count>0;};
        add.Click+=(_,_)=>{Values=values.CheckedItems.Cast<string>().ToArray();if(Values.Length==0)return;DialogResult=DialogResult.OK;readyToClose=true;Close();};
        FormClosing+=async(_,e)=>{if(readyToClose||request is null)return;e.Cancel=true;if(closing)return;closing=true;request.Cancel();status.Text="Завершение анализа и очистка сеанса…";await active;if(!IsDisposed){if(cleanupNotice is not null)Ui.Error(this,cleanupNotice);readyToClose=true;Close();}};
        RefreshMode();
    }
    private OpenCodeConnection Connection()=>new(address.Text.Trim(),username.Text,password.Text);
    private void ClearValues(){values.Items.Clear();add.Enabled=false;}
    private void RefreshMode()
    {
        openCodeControls.Visible=acknowledge.Visible=OpenCode;model.Visible=!OpenCode;acknowledge.Checked=false;
        description.Text=OpenCode?"LocalRedact → OpenCode на этом компьютере → выбранная подключённая модель. Ключ модели вводить не нужно. Передаётся только вставленный текст (до 4 000 байт), он может сохраниться в журналах OpenCode/провайдера. Сначала подключитесь и явно выберите модель.":"Запустите установленную модель на этом компьютере. Отключите облачные функции сервера для конфиденциального текста. Фрагмент — до 4 000 байт UTF-8.";
        status.Text="Выберите значения из ответа и добавьте их в словарь. Изменений документов без вашего выбора нет.";RefreshButtons();
    }
    private void RefreshButtons()
    {
        bool idle=request is null;server.Enabled=model.Enabled=address.Enabled=username.Enabled=password.Enabled=sample.Enabled=openCodeModels.Enabled=acknowledge.Enabled=idle;
        connect.Enabled=idle;stop.Enabled=!idle;run.Enabled=idle&&(!OpenCode||connected&&openCodeModels.SelectedItem is OpenCodeChoice&&acknowledge.Checked);
    }
    private void Start(Func<CancellationToken,Task> operation){if(request is not null)return;active=Run(operation);}
    private async Task Run(Func<CancellationToken,Task> operation)
    {
        using var token=new CancellationTokenSource();request=token;cleanupNotice=null;ClearValues();RefreshButtons();
        try{await operation(token.Token);}catch(OperationCanceledException){if(!IsDisposed)status.Text="Запрос отменён.";}
        catch(Exception error){if(error is ProcessingException&&error.Message.Contains("LocalRedact text analysis",StringComparison.Ordinal))cleanupNotice=error.Message;if(!IsDisposed)status.Text=Ui.Message(error,"Не удалось выполнить запрос. Проверьте подключение.");}
        finally{request=null;if(!IsDisposed){RefreshButtons();add.Enabled=values.CheckedItems.Count>0;}}
    }
    private async Task Connect(CancellationToken cancel)
    {
        connected=false;openCodeModels.Items.Clear();status.Text="Проверка OpenCode и загрузка подключённых моделей. Текст не отправляется…";
        var found=await OpenCodeModel.Inspect(Connection(),cancel);if(IsDisposed)return;
        openCodeModels.Items.AddRange(found.Models.Cast<object>().ToArray());openCodeModels.SelectedIndex=-1;connected=found.Version=="1.18.21";
        status.Text=found.Version!="1.18.21"?"Обнаружен OpenCode "+found.Version+". Этот адаптер отправляет текст только в 1.18.21.":found.Models.Length==0?"Подключённых моделей нет. Настройте провайдера в OpenCode; настройки должны быть доступны отдельной рабочей папке.":"OpenCode "+found.Version+" подключён. Выберите модель из списка; автоматически модель не выбирается.";
    }
    private async Task FindValues(CancellationToken cancel)
    {
        status.Text=OpenCode?"Анализ через OpenCode…":"Запрос к локальному серверу…";
        string[] found;string? notice=null;
        if(OpenCode){if(!connected||!acknowledge.Checked||openCodeModels.SelectedItem is not OpenCodeChoice selected)throw new ProcessingException("Подключитесь к OpenCode, выберите модель и подтвердите передачу текста.");var result=await OpenCodeModel.Suggest(Connection(),selected,sample.Text,cancel);found=result.Values;notice=result.Notice;cleanupNotice=notice;}
        else found=await LocalModel.Suggest(server.SelectedIndex==1,model.Text.Trim(),sample.Text,cancel);
        if(IsDisposed)return;values.Items.AddRange(found.Cast<object>().ToArray());status.Text=(found.Length==0?"Совпадений нет.":$"Предложено значений — {found.Length}. Выберите нужные для словаря.")+(notice is null?"":" "+notice);
    }
}

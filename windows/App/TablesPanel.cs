namespace LocalRedact;

internal sealed class TablesPanel : UserControl
{
    private readonly Func<string[]> dictionary;
    private readonly Func<string> profile;
    private readonly Func<FragmentSettings> fragments;
    private readonly Action<bool> busy;
    private readonly ComboBox delimiter=Ui.Delimiters(),method=Choice(["Обобщение", "Перемешивание", "Декомпозиция", "Агрегация"]),format=Choice(["XLSX","CSV","JSON"]),culture=Choice(["Русские числа: 12,5","Числа с точкой: 12.5"]);
    private readonly NumericUpDown sheet=new(){Minimum=1,Maximum=999,Value=1,Width=55},k=new(){Minimum=2,Maximum=100,Value=5,Width=55},l=new(){Minimum=1,Maximum=20,Value=1,Width=55};
    private readonly DataGridView rules=Grid(false),preview=Grid(true);
    private readonly TextBox report=Ui.Editor(true);
    private readonly CheckBox suppress=new(){Text="Исключать группы ниже порогов",Checked=true,AutoSize=true},random=new(){Text="Случайный порядок строк",Checked=true,AutoSize=true},reviewed=new(){Text="Проверил результат и отчёт",AutoSize=true};
    private readonly Button analyze=Ui.Button("Рассчитать и показать"),save=Ui.Button("Сохранить результат…"),load=Ui.Button("Загрузить таблицу…"),join=Ui.Button("Собрать две части…");
    private readonly ProgressPanel progress=new(true);
    private readonly List<Control> inputs=[];
    private TableData? data;
    private PreparedTable? prepared;
    private string path="";
    private bool filling;
    private Task active=Task.CompletedTask;
    internal bool IsWorking {get;private set;}
    internal Task WaitForWork()=>active;
    internal void CancelWork()=>progress.Cancel();
    private static ComboBox Choice(string[] values){var c=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=170};c.Items.AddRange(values);c.SelectedIndex=0;return c;}
    private static DataGridView Grid(bool readOnly)=>new(){Dock=DockStyle.Fill,ReadOnly=readOnly,AllowUserToAddRows=false,AllowUserToDeleteRows=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.None,RowHeadersVisible=false,SelectionMode=DataGridViewSelectionMode.CellSelect,BackgroundColor=SystemColors.Window};
    internal TablesPanel(Func<string[]> dictionary,Func<string> profile,Func<FragmentSettings> fragments,Action<bool> busy)
    {
        this.dictionary=dictionary;this.profile=profile;this.fragments=fragments;this.busy=busy;Dock=DockStyle.Fill;
        var layout=Ui.Grid(1,9);for(int i=0;i<9;i++)layout.RowStyles.Add(new RowStyle(i is 2 or 5 or 6?SizeType.Percent:SizeType.AutoSize,i==2?32:i==5?30:i==6?38:0));
        layout.Controls.Add(Ui.Label("CSV с заголовками · плоский JSON · один лист XLSX. До 16 МиБ, 50 000 записей, 128 колонок, 500 000 ячеек."),0,0);
        var row=Ui.Flow(load,Ui.Label("Разделитель"),delimiter,Ui.Label("Лист XLSX №"),sheet);layout.Controls.Add(row,0,1);
        rules.Columns.Add(new DataGridViewTextBoxColumn{Name="column",HeaderText="Колонка",ReadOnly=true,Width=145});
        rules.Columns.Add(new DataGridViewComboBoxColumn{Name="action",HeaderText="Действие",Width=145,DataSource=new[]{"Автопоиск","Удалить колонку","Псевдоним целиком","Числовой интервал","Год даты","Месяц даты","Префикс текста"}});
        rules.Columns.Add(new DataGridViewTextBoxColumn{Name="parameter",HeaderText="Шаг / длина",Width=75});
        foreach(var (name,title) in new[]{("qi","Сочетания QI"),("sensitive","Разнообразие l"),("shuffle","Мешать вместе")})rules.Columns.Add(new DataGridViewCheckBoxColumn{Name=name,HeaderText=title,Width=80});
        rules.Columns.Add(new DataGridViewComboBoxColumn{Name="part",HeaderText="Часть",Width=65,DataSource=new[]{"1","2"}});
        rules.Columns.Add(new DataGridViewCheckBoxColumn{Name="measure",HeaderText="Сумма / среднее",Width=85});layout.Controls.Add(rules,0,2);
        layout.Controls.Add(Ui.Flow(Ui.Label("Метод"),method,Ui.Label("k"),k,Ui.Label("l"),l,Ui.Label("Выход"),format,culture),0,3);
        layout.Controls.Add(Ui.Flow(suppress,random,analyze),0,4);layout.Controls.Add(preview,0,5);layout.Controls.Add(report,0,6);
        layout.Controls.Add(Ui.Flow(reviewed,save,join),0,7);layout.Controls.Add(progress,0,8);Controls.Add(layout);
        inputs.AddRange([row,rules,method,k,l,format,culture,suppress,random,analyze,reviewed,join]);
        load.Click+=(_,_)=>Start(LoadTable);analyze.Click+=(_,_)=>Start(Analyze);save.Click+=(_,_)=>Start(Save);join.Click+=(_,_)=>Start(Join);
        rules.CurrentCellDirtyStateChanged+=(_,_)=>{if(rules.IsCurrentCellDirty)rules.CommitEdit(DataGridViewDataErrorContexts.Commit);};
        rules.CellValueChanged+=(_,_)=>InvalidatePreview();rules.DataError+=(_,e)=>{e.ThrowException=false;InvalidatePreview();};
        foreach(var c in new[]{method,format,culture})c.SelectedIndexChanged+=(_,_)=>InvalidatePreview();
        delimiter.SelectedIndexChanged+=(_,_)=>InvalidateSource();sheet.ValueChanged+=(_,_)=>InvalidateSource();
        k.ValueChanged+=(_,_)=>InvalidatePreview();l.ValueChanged+=(_,_)=>InvalidatePreview();suppress.CheckedChanged+=(_,_)=>InvalidatePreview();random.CheckedChanged+=(_,_)=>InvalidatePreview();
        reviewed.CheckedChanged+=(_,_)=>RefreshButtons();RefreshButtons();
        report.Text="Загрузите таблицу. QI — поля, по сочетанию которых можно узнать человека (например, возраст, город и должность). Для l выберите чувствительные сведения. Прямые идентификаторы удалите или замените псевдонимами. Автопоиск может пропускать сведения.\r\nШаг числового интервала — например 10; префикс — число оставленных символов. Даты: дд.ММ.гггг или гггг-ММ-дд. Экспорт содержит только значения; оформление и типы исходной книги не сохраняются.";
    }
    private void Start(Func<Task> operation){if(IsWorking)return;active=Run(operation);}
    private async Task Run(Func<Task> operation){try{await operation();}catch(Exception e){if(!IsDisposed)report.Text=Ui.Message(e,"Не удалось обработать таблицу. Проверьте формат и настройки.");}finally{if(!IsDisposed)RefreshButtons();}}
    private void SetBusy(bool value){IsWorking=value;foreach(var c in inputs)c.Enabled=!value;save.Enabled=false;busy(value);if(!value)progress.Stop();RefreshButtons();}
    private void RefreshButtons(){analyze.Enabled=!IsWorking&&data is not null;save.Enabled=!IsWorking&&prepared is not null&&reviewed.Checked;}
    internal void InvalidatePreview(){if(filling)return;if(prepared is not null)report.Text="Настройки изменены. Рассчитайте результат повторно перед сохранением.";prepared=null;reviewed.Checked=false;preview.Rows.Clear();preview.Columns.Clear();RefreshButtons();}
    private void InvalidateSource(){if(filling)return;InvalidatePreview();data=null;rules.Rows.Clear();report.Text="Настройки чтения изменены. Загрузите таблицу повторно.";RefreshButtons();}
    private async Task LoadTable(){using var picker=new OpenFileDialog{Filter="Таблицы|*.csv;*.json;*.xlsx",Title="Таблица с заголовками"};if(picker.ShowDialog(this)!=DialogResult.OK)return;InvalidatePreview();data=null;path=picker.FileName;char sep=Ui.SelectedDelimiter(delimiter);int number=(int)sheet.Value;SetBusy(true);var control=progress.Start();try{var read=await Task.Run(()=>TableFiles.Read(path,sep,number,control));if(IsDisposed)return;data=read;filling=true;rules.Rows.Clear();for(int i=0;i<read.Headers.Length;i++)rules.Rows.Add(read.Headers[i],"Автопоиск","10",false,false,false,i%2==0?"1":"2",false);filling=false;ShowTable(read.Headers,read.Rows);report.Text=$"Загружено записей: {read.Rows.Count}. Показаны первые 100. Выберите QI и действия для колонок; затем рассчитайте результат.\r\n"+string.Join("\r\n",read.Warnings);}finally{filling=false;SetBusy(false);}}
    private TableOptions Options(){rules.EndEdit();var cols=rules.Rows.Cast<DataGridViewRow>().Select((r,i)=>{int a=Array.IndexOf(new[]{"Автопоиск","Удалить колонку","Псевдоним целиком","Числовой интервал","Год даты","Месяц даты","Префикс текста"},Convert.ToString(r.Cells[1].Value));if(a<0||!decimal.TryParse(Convert.ToString(r.Cells[2].Value),System.Globalization.NumberStyles.Number,System.Globalization.CultureInfo.CurrentCulture,out decimal p))throw new ProcessingException("Проверьте действие и числовой параметр каждой колонки.");bool Flag(int n)=>r.Cells[n].Value is true;return new TableColumn(i,(TableAction)a,p,Flag(3),Flag(4),Flag(5),Convert.ToString(r.Cells[6].Value)=="2"?2:1,Flag(7));}).ToArray();return new(new[]{"generalize","shuffle","decompose","aggregate"}[method.SelectedIndex],cols,(int)k.Value,(int)l.Value,suppress.Checked,random.Checked,new[]{"xlsx","csv","json"}[format.SelectedIndex],Ui.SelectedDelimiter(delimiter),culture.SelectedIndex==0?"ru-RU":"invariant",profile(),dictionary(),fragments());}
    private void ShowTable(string[] headers,IReadOnlyList<string[]> rows){preview.Rows.Clear();preview.Columns.Clear();for(int i=0;i<headers.Length;i++)preview.Columns.Add("c"+i,headers[i]);foreach(var row in rows.Take(100))preview.Rows.Add(row.Cast<object>().ToArray());}
    private async Task Analyze(){if(data is null)return;var options=Options();var snapshot=data;InvalidatePreview();SetBusy(true);var control=progress.Start();try{var result=await Task.Run(()=>TableAnalysis.Prepare(snapshot,options,control));if(IsDisposed)return;prepared=result;ShowTable(result.Headers,result.Rows);report.Text="Результат · первые 100 строк"+(result.SecondRows is null?"":" первой части; вторая часть хранится отдельно")+"\r\n"+TableAnalysis.Describe(result.Report);}finally{SetBusy(false);}}
    private string? Folder(string title){using var picker=new FolderBrowserDialog{Description=title,UseDescriptionForTitle=true};return picker.ShowDialog(this)==DialogResult.OK?picker.SelectedPath:null;}
    private async Task Save(){if(prepared is null||!reviewed.Checked)return;var snapshot=prepared;if(TableAnalysis.Stamp(Options())!=snapshot.Report.SettingsStamp){InvalidatePreview();throw new ProcessingException("Настройки изменились. Рассчитайте результат повторно.");}string? first=Folder("Папка результата / первой части");if(first is null)return;string? second=snapshot.SecondRows is null?null:Folder("Отдельная папка второй части — настройте раздельный доступ самостоятельно");if(snapshot.SecondRows is not null&&second is null)return;SetBusy(true);var control=progress.Start();try{var result=await Task.Run(()=>TableExport.Save(path,first,second,snapshot,control));if(IsDisposed)return;report.Text=result.Report+"\r\nСохранено: "+result.Directory+(result.SecondDirectory is null?"":"\r\nВторая часть: "+result.SecondDirectory);Ui.OpenFolder(this,result.Directory);}finally{SetBusy(false);}}
    private async Task Join(){using var a=new OpenFileDialog{Filter="Части таблицы|*.csv;*.json;*.xlsx",Title="Выберите первую часть"};if(a.ShowDialog(this)!=DialogResult.OK)return;using var b=new OpenFileDialog{Filter=a.Filter,Title="Выберите вторую часть"};if(b.ShowDialog(this)!=DialogResult.OK)return;string? dest=Folder("Папка собранной обработанной таблицы");if(dest is null)return;string outputFormat=new[]{"xlsx","csv","json"}[format.SelectedIndex];char sep=Ui.SelectedDelimiter(delimiter);SetBusy(true);var control=progress.Start();try{var result=await Task.Run(()=>TableExport.Join(a.FileName,b.FileName,dest,outputFormat,sep,control));if(IsDisposed)return;report.Text=result.Report+"\r\n"+result.Directory;Ui.OpenFolder(this,result.Directory);}finally{SetBusy(false);}}
}

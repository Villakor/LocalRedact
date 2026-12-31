namespace LocalRedact;

internal sealed class RestoreValuesDialog : Form
{
    private readonly ListView list=new(){Dock=DockStyle.Fill,View=View.Details,CheckBoxes=true,FullRowSelect=true,MultiSelect=false};
    private readonly TextBox context=Ui.Editor(true);
    private readonly CheckBox confirmed=new(){Text="Проверил соответствия и контекст. Восстановить выбранные значения.",AutoSize=true};
    private readonly Button apply=Ui.Button("Применить выбор");
    internal HashSet<string>? Labels {get;private set;}
    internal RestoreValuesDialog(RestoreAudit audit) {
        Text="Проверка восстановления значений";Size=new(1080,720);MinimumSize=new(820,560);StartPosition=FormStartPosition.CenterParent;
        var layout=Ui.Grid(1,5);layout.Padding=new Padding(12);layout.RowStyles.Add(new(SizeType.AutoSize));layout.RowStyles.Add(new(SizeType.Percent,65));layout.RowStyles.Add(new(SizeType.Percent,35));layout.RowStyles.Add(new(SizeType.AutoSize));layout.RowStyles.Add(new(SizeType.AutoSize));
        var hint=Ui.Label("Замены без меток похожи на обычные значения. Проверьте каждый выбранный пункт и его контекст, особенно после внешних правок. Изменённые или исчезнувшие значения не угадываются. Не выбирайте совпадение, если оно относится к другим данным. Выбор действует на все точные вхождения значения в этом файле.");hint.MaximumSize=new(1000,0);layout.Controls.Add(hint,0,0);
        list.Columns.Add("Синтетическое значение",270);list.Columns.Add("Исходное значение",270);list.Columns.Add("Найдено / исходно",145);list.Columns.Add("Метка карты",150);
        foreach(var e in audit.Entries??[]) {var item=new ListViewItem(e.Replacement){Tag=e,Checked=e.Found>0&&e.Found==e.Expected};item.SubItems.AddRange([e.Original,e.Found+" / "+e.Expected,e.Label]);list.Items.Add(item);}
        list.ItemChecked+=(_,e)=>{if(e.Item.Tag is RestoreEntry x&&x.Found==0&&e.Item.Checked)e.Item.Checked=false;RefreshApply();};
        list.SelectedIndexChanged+=(_,_)=>{if(list.SelectedItems.Count==1&&list.SelectedItems[0].Tag is RestoreEntry e)context.Text="Локальный контекст после внешних правок:"+Environment.NewLine+e.Context;};
        layout.Controls.Add(list,0,1);layout.Controls.Add(context,0,2);layout.Controls.Add(confirmed,0,3);confirmed.CheckedChanged+=(_,_)=>RefreshApply();
        var cancel=Ui.Button("Отмена",Close);CancelButton=cancel;
        apply.Click+=(_,_)=>{Labels=list.CheckedItems.Cast<ListViewItem>().Select(i=>((RestoreEntry)i.Tag!).Label).ToHashSet(StringComparer.Ordinal);DialogResult=DialogResult.OK;Close();};
        layout.Controls.Add(Ui.Flow(apply,Ui.Button("Снять все",()=>{foreach(ListViewItem i in list.Items)i.Checked=false;}),cancel),0,4);Controls.Add(layout);RefreshApply();
    }
    private void RefreshApply()=>apply.Enabled=confirmed.Checked&&list.CheckedItems.Count>0;
}

namespace LocalRedact;

internal sealed class FileReviewDialog : Form
{
    private readonly string path;
    private readonly BatchOptions options;
    private readonly FileReviewDecision? initial;
    private readonly ListView list = new() { Dock = DockStyle.Fill, CheckBoxes = true, View = View.Details, FullRowSelect = true, MultiSelect = false };
    private readonly TextBox context = Ui.Editor(true), literal = new() { Dock = DockStyle.Fill };
    private readonly Label status = Ui.Status();
    private readonly Button apply = Ui.Button("Применить решения"), add = Ui.Button("Обезличить все такие");
    private readonly ProgressPanel progress = new();
    private readonly List<string> added = [];
    private HashSet<string> excluded = new(StringComparer.Ordinal);
    private FileReview? preview;
    private bool working, refreshedInitial;
    private Task activeScan = Task.CompletedTask;
    private bool closeRequested, readyToClose;
    public FileReviewDecision? Decision { get; private set; }
    internal FileReviewDialog(string path, BatchOptions options, FileReviewDecision? initial)
    {
        this.path = path; this.options = options; this.initial = initial;
        if (initial is not null && (initial.PolicyStamp == PolicyCatalog.Stamp(options.ProfileId, options.Fragments) || initial.PolicyStamp is null && options.ProfileId == PolicyCatalog.BasicProfileId && FragmentCatalog.IsDefault(options.Fragments))) { added.AddRange(initial.Added); excluded = new(initial.Excluded, StringComparer.Ordinal); }
        Text = "Просмотр файла · " + Path.GetFileName(path); Size = new(920, 680); MinimumSize = new(740, 560); StartPosition = FormStartPosition.CenterParent;
        var layout = Ui.Grid(1, 7); layout.Padding = new Padding(14);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 65));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 35)); for (int i = 3; i < 7; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(Ui.Label("Решение применяется ко всем точным повторениям значения в этом файле."), 0, 0);
        list.Columns.Add("Значение", 260); list.Columns.Add("Причина", 440); layout.Controls.Add(list, 0, 1); layout.Controls.Add(context, 0, 2);
        layout.Controls.Add(Ui.PathRow(add, literal), 0, 3); layout.Controls.Add(progress, 0, 4); layout.Controls.Add(status, 0, 5);
        var close = Ui.Button("Закрыть", Close);
        layout.Controls.Add(Ui.Flow(apply, Ui.Button("Отчёт…", () => { if (preview?.PolicyReport is { } report) PolicyReportDialog.Show(this, report); }), Ui.Button("Заменять все", () => CheckAll(true)), Ui.Button("Оставить все", () => CheckAll(false)), close), 0, 6);
        Controls.Add(layout); apply.Enabled = false; CancelButton = close;
        Shown += async (_, _) => { activeScan = Scan(); await activeScan; };
        FormClosing += async (_, e) => {
            if (readyToClose || !working) return;
            e.Cancel = true; progress.Cancel();
            if (closeRequested) return;
            closeRequested = true; await activeScan;
            if (!IsDisposed) { readyToClose = true; Close(); }
        };
        list.ItemChecked += (_, e) => { if (working || e.Item.Tag is not ReviewFinding f) return; if (f.Required && !e.Item.Checked) { e.Item.Checked = true; status.Text = "Обязательную категорию нельзя исключить в этом профиле."; return; } if (e.Item.Checked) excluded.Remove(f.Value); else excluded.Add(f.Value); };
        list.SelectedIndexChanged += (_, _) => { if (list.SelectedItems.Count == 1 && list.SelectedItems[0].Tag is ReviewFinding f) context.Text = (f.Required ? "Обязательно. " : "") + PolicyCatalog.ActionTitle(f.Action) + ". " + f.Reason + Environment.NewLine + f.Context; };
        add.Click += async (_, _) => {
            try { var value = literal.Text; if (value.Length == 0) return; Redactor.ValidateDictionary(added.Append(value).Distinct(StringComparer.Ordinal).ToArray()); if (!added.Contains(value, StringComparer.Ordinal)) added.Add(value); excluded.Remove(value); literal.Clear(); activeScan = Scan(); await activeScan; }
            catch (Exception e) { status.Text = Ui.Message(e, "Не удалось добавить правило."); }
        };
        apply.Click += (_, _) => { if (preview is null || working) return; Decision = new(preview.Fingerprint, new(excluded, StringComparer.Ordinal), added.ToArray(), PolicyCatalog.Stamp(options.ProfileId, options.Fragments)); DialogResult = DialogResult.OK; Close(); };
    }
    private void CheckAll(bool replace) { if (working) return; foreach (ListViewItem item in list.Items) item.Checked = replace || item.Tag is ReviewFinding { Required: true }; }
    private async Task Scan()
    {
        if (working) return; working = true; apply.Enabled = add.Enabled = literal.Enabled = list.Enabled = false;
        var control = progress.Start(); status.Text = "Чтение файла…";
        try
        {
            var result = await Task.Run(() => Review.File(path, options, added.ToArray(), control));
            if (IsDisposed) return;
            if (!refreshedInitial) { if (initial is not null && initial.Fingerprint != result.Fingerprint) excluded.Clear(); refreshedInitial = true; }
            preview = result; list.BeginUpdate(); list.Items.Clear();
            foreach (var f in result.Findings) { if (f.Required) excluded.Remove(f.Value); var item = new ListViewItem(f.Value) { Tag = f, Checked = !excluded.Contains(f.Value) }; item.SubItems.Add((f.Required ? "Обязательно · " : "") + DataClassifier.Title(f) + " · " + PolicyCatalog.ActionTitle(f.Action) + " · " + f.Reason); list.Items.Add(item); }
            list.EndUpdate(); status.Text = "Уникальных значений — " + result.Findings.Count; context.Text = result.PolicyReport is { } policy ? PolicyAudit.Describe(policy) : string.Join(Environment.NewLine, result.Issues); apply.Enabled = true;
        }
        catch (Exception e) { preview = null; if (!IsDisposed) status.Text = Ui.Message(e, "Не удалось просмотреть файл."); }
        finally { working = false; if (!IsDisposed) { progress.Stop(); add.Enabled = literal.Enabled = list.Enabled = true; } }
    }
}

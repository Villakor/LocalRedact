namespace LocalRedact;

internal sealed record PickerItem(string Value, string Title)
{
    public override string ToString() => Title;
}
internal sealed class RestorePanel : UserControl
{
    private readonly TextBox source = new() { Dock = DockStyle.Fill, ReadOnly = true }, destination = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly TextBox password = new() { UseSystemPasswordChar = true, Width = 240, PlaceholderText = "Пароль восстановления", MaxLength = 1024 };
    private readonly ComboBox delimiter = Ui.Delimiters(), session = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 400 }, baseline = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 400 };
    private readonly TextBox auditText = Ui.Editor(true);
    private readonly Label status = Ui.Status();
    private readonly CheckBox acknowledged = new() { Text = "Проверил замечания. Восстановить сохранившиеся известные метки.", AutoSize = true, Visible = false };
    private readonly Button inspect = Ui.Button("Проверить замены"), run = Ui.Button("Восстановить и сохранить"), reveal = Ui.Button("Открыть результат");
    private readonly ProgressPanel progress = new();
    private readonly Control baselineRow, csvRow;
    private readonly List<Control> inputs = [];
    private RestoreAudit? audit;
    private HashSet<string>? chosenLabels;
    private readonly Button reviewValues = Ui.Button("Проверить значения…");
    private bool busy, refreshing;
    private string? resultFolder;
    private Task active = Task.CompletedTask;
    internal bool IsWorking => busy;
    internal Task WaitForWork() => active;
    internal RestorePanel()
    {
        Dock = DockStyle.Fill;
        var layout = Ui.Grid(1, 10); for (int i = 0; i < 9; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var hint = Ui.Label("Выберите файл после внешних правок. Проверьте метки и восстановите обратимые замены в отдельную копию. Очистка специальных данных карт и секретов в новых файлах необратима."); hint.MaximumSize = new(780, 0); layout.Controls.Add(hint, 0, 0);
        var sourceRow = Ui.PathRow(Ui.Button("Выбрать файл…", ChooseFile), source); var destinationRow = Ui.PathRow(Ui.Button("Папка сохранения…", ChooseFolder), destination);
        layout.Controls.Add(sourceRow, 0, 1); layout.Controls.Add(destinationRow, 0, 2);
        csvRow = Ui.Flow(password, Ui.Label("CSV"), delimiter); layout.Controls.Add(csvRow, 0, 3);
        var mapRow = Ui.Flow(Ui.Label("Карта запуска"), session); layout.Controls.Add(mapRow, 0, 4);
        baselineRow = Ui.Flow(Ui.Label("Исходная обезличенная копия"), baseline); baselineRow.Visible = false; layout.Controls.Add(baselineRow, 0, 5);
        var actions = Ui.Flow(inspect, reviewValues, run, reveal);
        reviewValues.Click += (_, _) => { if (audit is not { FormatMode: true } a) return; using var dialog = new RestoreValuesDialog(a); if (dialog.ShowDialog(this) == DialogResult.OK) { chosenLabels = dialog.Labels; RefreshRun(); } }; layout.Controls.Add(actions, 0, 6); layout.Controls.Add(acknowledged, 0, 7);
        var state = Ui.Grid(1, 2); state.AutoSize = true; state.Controls.Add(progress, 0, 0); state.Controls.Add(status, 0, 1); layout.Controls.Add(state, 0, 8);
        layout.Controls.Add(auditText, 0, 9); Controls.Add(layout);
        inputs.AddRange([sourceRow, destinationRow, csvRow, mapRow, baselineRow, acknowledged]);
        password.TextChanged += (_, _) => { if (!busy) InvalidateAudit(); };
        delimiter.SelectedIndexChanged += (_, _) => InvalidateAudit();
        session.SelectedIndexChanged += (_, _) => { if (!refreshing) InvalidateAudit(); };
        baseline.SelectedIndexChanged += (_, _) => { if (!refreshing) { acknowledged.Checked = false; status.Text = "Исходная копия изменена. Повторите проверку."; RefreshRun(); } };
        acknowledged.CheckedChanged += (_, _) => RefreshRun();
        inspect.Click += async (_, _) => { active = Inspect(); await active; };
        run.Click += async (_, _) => { active = RestoreFile(); await active; };
        reveal.Click += (_, _) => { if (resultFolder is not null) Ui.OpenFolder(this, resultFolder); };
        LoadSessions(); reveal.Enabled = false; RefreshRun();
    }
    internal void CancelWork() => progress.Cancel();
    private string Selected(ComboBox picker) => (picker.SelectedItem as PickerItem)?.Value ?? "";
    private void LoadSessions()
    {
        refreshing = true; session.Items.Clear(); session.Items.Add(new PickerItem("", "Определить по меткам"));
        try { foreach (var s in RestoreStore.Sessions()) session.Items.Add(new PickerItem(s.Id, s.Date.ToString("g") + " · " + s.Id[^8..])); }
        catch { status.Text = "Не удалось прочитать список карт."; }
        session.SelectedIndex = 0; refreshing = false;
    }
    private void InvalidateAudit()
    {
        audit = null; chosenLabels = null; auditText.Clear(); acknowledged.Checked = false; acknowledged.Visible = false; baselineRow.Visible = false;
        resultFolder = null; reveal.Enabled = false; status.Text = ""; RefreshRun();
    }
    private void RefreshRun()
    {
        reviewValues.Enabled = !busy && audit is { FormatMode: true, MayRestore: true };
        inspect.Enabled = !busy && source.Text.Length > 0 && password.Text.Length >= 8;
        run.Enabled = !busy && destination.Text.Length > 0 && password.Text.Length >= 8 && audit?.MayRestore == true &&
            (audit.FormatMode ? chosenLabels is { Count: > 0 } : !audit.HasWarnings || acknowledged.Checked) && Selected(baseline) == (audit.Baseline ?? "");
    }
    private void ChooseFile()
    {
        using var picker = new OpenFileDialog { Filter = "Поддерживаемые форматы|*.txt;*.log;*.csv;*.json;*.docx;*.xlsx" };
        if (picker.ShowDialog(this) == DialogResult.OK) { source.Text = picker.FileName; LoadSessions(); refreshing = true; baseline.Items.Clear(); refreshing = false; InvalidateAudit(); }
    }
    private void ChooseFolder()
    { using var picker = new FolderBrowserDialog { Description = "Папка сохранения", UseDescriptionForTitle = true }; if (picker.ShowDialog(this) == DialogResult.OK) { destination.Text = picker.SelectedPath; RefreshRun(); } }
    private WorkControl Start()
    { busy = true; foreach (var c in inputs) c.Enabled = false; resultFolder = null; reveal.Enabled = false; status.Text = ""; RefreshRun(); return progress.Start(); }
    private void Stop()
    { busy = false; if (IsDisposed) return; progress.Stop(); foreach (var c in inputs) c.Enabled = true; RefreshRun(); }
    private async Task Inspect()
    {
        var input = source.Text; var secret = password.Text; var separator = Ui.SelectedDelimiter(delimiter);
        string? map = Selected(session) is { Length: > 0 } id ? id : null;
        string? original = Selected(baseline) is { Length: > 0 } file ? file : null;
        if (!baselineRow.Visible) original = null;
        acknowledged.Checked = false;
        var control = Start();
        try
        {
            var result = await Task.Run(() => RestoreInspection.Inspect(input, separator, secret, map, original, control));
            if (IsDisposed) return; audit = result; chosenLabels = null;
            refreshing = true;
            var selectedMap = session.Items.Cast<PickerItem>().FirstOrDefault(i => i.Value == result.BatchId);
            if (selectedMap is not null) session.SelectedItem = selectedMap;
            baseline.Items.Clear(); baseline.Items.Add(new PickerItem("", "Определить по меткам"));
            foreach (string path in result.Baselines) baseline.Items.Add(new PickerItem(path, path));
            baseline.SelectedItem = baseline.Items.Cast<PickerItem>().First(i => i.Value == (result.Baseline ?? ""));
            baselineRow.Visible = result.Baselines.Length > 1; refreshing = false;
            acknowledged.Visible = result.HasWarnings && !result.FormatMode;
            auditText.Text = Describe(result);
        }
        catch (Exception e) { audit = null; if (!IsDisposed) { auditText.Clear(); status.Text = Ui.Message(e, "Не удалось проверить метки."); } }
        finally { refreshing = false; Stop(); }
    }
    private static string Describe(RestoreAudit a)
    {
        var lines = new List<string>();
        if (a.FormatMode) lines.Add(a.Modified ? "Синтетические значения без меток: файл изменён после обезличивания. Откройте «Проверить значения…», проверьте соответствия и выберите восстанавливаемое." : "Синтетические значения без меток: выбрана карта исходного файла. Откройте «Проверить значения…»." );
        if (a.Repaired > 0) lines.Add($"Подтверждённых картой меток с исправлением пробелов/регистра — {a.Repaired}. Цифры и буквы значений не угадываются.");
        lines.Add( $"Сохранившихся известных замен — {a.Known}");
        if (a.Baseline is not null) lines.Add("Сравнение с " + a.Baseline);
        if (a.BaselineRequired) lines.Add("Выберите исходную копию и повторите проверку.");
        if (a.ForeignBatches) lines.Add("Есть метки других запусков. Разделите наборы перед восстановлением.");
        if (a.LegacyMap) lines.Add("У старой карты нет истории меток по файлам. Сравнение исчезнувших вхождений доступно для новых запусков.");
        if (a.Unknown.Length > 0) { lines.Add($"Неизвестные метки — {a.Unknown.Length}"); lines.AddRange(a.Unknown.Take(50)); }
        if (a.Damaged.Length > 0) { lines.Add($"Возможные повреждённые метки — {a.Damaged.Length}"); lines.AddRange(a.Damaged.Take(50)); }
        if (a.Added is { Length: > 0 }) { lines.Add($"Дополнительных вхождений после внешних правок — {a.Added.Sum(m => m.Count)}. Проверьте, что повторы относятся к нужным данным."); lines.AddRange(a.Added.Take(50).Select(m => m.Label + " · " + m.Count)); }
        if (a.Missing.Length > 0) {
            lines.Add($"Исчезнувшие вхождения — {a.Missing.Sum(m => m.Count)}. Фрагменты могли быть удалены при редактировании.");
            lines.AddRange(a.Missing.Take(50).Select(m => m.Label + " · " + m.Count + Environment.NewLine + "Пример исходного контекста · " + m.Context));
        }
        if (a.Unknown.Length > 50 || a.Damaged.Length > 50 || a.Missing.Length > 50) lines.Add("В каждом списке показаны первые 50 значений. Счётчики учитывают весь файл.");
        return string.Join(Environment.NewLine + Environment.NewLine, lines);
    }
    private async Task RestoreFile()
    {
        if (audit is not { MayRestore: true } checkedFile || !run.Enabled) return;
        var input = source.Text; var target = destination.Text; var secret = password.Text; var separator = Ui.SelectedDelimiter(delimiter);
        var control = Start();
        try
        {
            var result = await Task.Run(() => Restore.File(input, target, separator, secret, checkedFile.Fingerprint, control, checkedFile.FormatMode ? new RestoreSelection(checkedFile.BatchId, checkedFile.Baseline!, new(chosenLabels!, StringComparer.Ordinal), true) : null));
            if (IsDisposed) return; resultFolder = Path.GetDirectoryName(result.Path); reveal.Enabled = true;
            status.Text = $"Восстановлено меток — {result.Replaced}. Неизвестных — {result.Unknown}.";
        }
        catch (Exception e) { if (!IsDisposed) status.Text = Ui.Message(e, "Не удалось сохранить восстановленную копию."); }
        finally { Stop(); }
    }
}

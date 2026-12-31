namespace LocalRedact;

internal sealed class TextReviewPanel : UserControl
{
    private readonly Func<string[]> getValues;
    private readonly Func<string> getProfile;
    private readonly Func<FragmentSettings> getFragments;
    private PolicyRunReport? policyReport;
    private readonly Button showReport = Ui.Button("Отчёт…");
    private readonly RichTextBox input = Editor(false), output = Editor(true);
    private readonly ListView matches = new() { Dock = DockStyle.Fill, CheckBoxes = true, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };
    private readonly Button find = Ui.Button("Найти совпадения"), apply = Ui.Button("Обезличить выбранное"), copy = Ui.Button("Скопировать результат");
    private readonly Label status = Ui.Status();
    private List<ReviewFinding> findings = [];
    private readonly HashSet<int> excluded = [];
    private bool working, refreshing, painting, analyzed;
    private int revision;
    private static RichTextBox Editor(bool readOnly) => new() { Dock = DockStyle.Fill, ReadOnly = readOnly, DetectUrls = false, WordWrap = false, Font = new Font("Consolas", 10), MaxLength = Redactor.MaxInputBytes, HideSelection = false };
    internal TextReviewPanel(Func<string[]> getValues, Func<string> getProfile, Func<FragmentSettings> getFragments)
    {
        this.getValues = getValues; this.getProfile = getProfile; this.getFragments = getFragments; Dock = DockStyle.Fill;
        var layout = Ui.Grid(1, 4);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 64)); layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 36)); layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var split = new SplitContainer { Size = new(800, 300), Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 420, Panel1MinSize = 200, Panel2MinSize = 180 };
        split.Panel1.Controls.Add(input); split.Panel1.Controls.Add(new Label { Text = "Исходный текст", Dock = DockStyle.Top, Height = 24 });
        split.Panel2.Controls.Add(matches); split.Panel2.Controls.Add(new Label { Text = "Совпадения · флажок включает замену", Dock = DockStyle.Top, Height = 24 });
        matches.Columns.Add("Значение", 180); matches.Columns.Add("Причина", 260);
        var mark = Ui.Button("Отметить выделенное", () => Mark(false)); var markAll = Ui.Button("Отметить все такие", () => Mark(true));
        var keepAll = Ui.Button("Оставить все такие", () => SetAll(false)); var replaceAll = Ui.Button("Заменять все такие", () => SetAll(true));
        layout.Controls.Add(split, 0, 0); layout.Controls.Add(Ui.Flow(find, apply, mark, markAll, keepAll, replaceAll), 0, 1);
        layout.Controls.Add(output, 0, 2); layout.Controls.Add(Ui.Flow(copy, showReport, status), 0, 3); Controls.Add(layout);
        input.AccessibleName = "Исходный текст"; output.AccessibleName = "Обезличенный текст";
        find.Click += async (_, _) => await Find(); apply.Click += (_, _) => Apply();
        input.TextChanged += (_, _) => { if (!painting) InvalidateFindings(); };
        input.KeyDown += async (_, e) => { if (e.Control && e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await Find(); } };
        matches.ItemChecked += (_, e) => { if (refreshing || e.Item.Tag is not ReviewFinding f) return; if (f.Required && !e.Item.Checked) { refreshing = true; e.Item.Checked = true; refreshing = false; status.Text = "Обязательную категорию нельзя исключить в этом профиле."; return; } if (e.Item.Checked) excluded.Remove(f.Id); else excluded.Add(f.Id); ClearResult(); PaintFindings(); };
        matches.SelectedIndexChanged += (_, _) => { if (matches.SelectedItems.Count == 1 && matches.SelectedItems[0].Tag is ReviewFinding f) { input.Select(f.Start, f.Length); input.ScrollToCaret(); } };
        copy.Click += (_, _) => { if (output.TextLength == 0) return; try { Clipboard.SetText(output.Text); status.Text = "Скопировано"; } catch { status.Text = "Не удалось скопировать."; } };
        showReport.Click += (_, _) => { if (policyReport is not null) PolicyReportDialog.Show(this, policyReport); };
        apply.Enabled = copy.Enabled = showReport.Enabled = false;
    }
    internal void CancelWork() { revision++; }
    internal void InvalidateFindings()
    {
        revision++; analyzed = false; findings = []; excluded.Clear(); matches.Items.Clear(); apply.Enabled = false; ClearResult(); PaintFindings();
        if (!working) status.Text = "";
    }
    private void ClearResult() { output.Clear(); copy.Enabled = showReport.Enabled = false; policyReport = null; }
    private async Task Find()
    {
        if (working || input.TextLength == 0) return;
        int id = ++revision; string sample = input.Text; working = true; find.Enabled = false; apply.Enabled = false; input.ReadOnly = true; ClearResult(); status.Text = "Поиск совпадений…";
        try
        {
            var values = getValues(); string profileId = getProfile(); var fragments = getFragments();
            var result = await Task.Run(() => Review.TextFindings(sample, values, profileId, fragments));
            if (IsDisposed || id != revision) return;
            findings = result; analyzed = true; excluded.Clear(); RefreshMatches(); apply.Enabled = true; status.Text = "Найдено совпадений — " + findings.Count;
        }
        catch (Exception e) { if (!IsDisposed && id == revision) status.Text = Ui.Message(e, "Не удалось проверить текст."); }
        finally { working = false; if (!IsDisposed) { find.Enabled = true; input.ReadOnly = false; } }
    }
    private void RefreshMatches()
    {
        refreshing = true; matches.BeginUpdate(); matches.Items.Clear();
        foreach (var f in findings.OrderBy(f => f.Start))
        { var item = new ListViewItem(f.Value.Replace('\r', ' ').Replace('\n', ' ')) { Checked = !excluded.Contains(f.Id), Tag = f }; item.SubItems.Add((f.Required ? "Обязательно · " : "") + DataClassifier.Title(f) + " · " + PolicyCatalog.ActionTitle(f.Action) + " · " + f.Reason); matches.Items.Add(item); }
        matches.EndUpdate(); refreshing = false; PaintFindings();
    }
    private void PaintFindings()
    {
        int start = input.SelectionStart, length = input.SelectionLength;
        painting = true;
        input.SelectAll(); input.SelectionBackColor = SystemColors.Window;
        foreach (var f in findings) { input.Select(f.Start, f.Length); input.SelectionBackColor = excluded.Contains(f.Id) ? Color.Gainsboro : Color.LightGoldenrodYellow; }
        input.Select(start, length); painting = false;
    }
    private void Mark(bool all)
    {
        if (working || input.SelectionLength == 0) return;
        if (!analyzed) { status.Text = "Сначала нажмите «Найти совпадения»."; return; }
        int start = input.SelectionStart, length = input.SelectionLength; string value = input.SelectedText;
        if (value.Length == 0) return;
        var ranges = new List<(int Start, int Length)>();
        if (all)
        {
            int offset = 0;
            while ((offset = input.Text.IndexOf(value, offset, StringComparison.Ordinal)) >= 0) { ranges.Add((offset, value.Length)); offset += value.Length; }
        }
        else ranges.Add((start, length));
        int nextId = findings.Count == 0 ? 0 : findings.Max(f => f.Id) + 1;
        foreach (var range in ranges)
        {
            int first = range.Start, end = range.Start + range.Length;
            var overlaps = findings.Where(f => f.Start < end && first < f.Start + f.Length).ToArray();
            if (overlaps.Length > 0) { first = Math.Min(first, overlaps.Min(f => f.Start)); end = Math.Max(end, overlaps.Max(f => f.Start + f.Length)); }
            findings.RemoveAll(f => f.Start < end && first < f.Start + f.Length);
            string? protection = overlaps.Select(f => f.Protection).Aggregate((string?)null, PolicyCatalog.StrongerProtection);
            string action = PolicyCatalog.Action(PolicyCatalog.GetProfile(getProfile()), "CUSTOM", PolicyCatalog.Classify("CUSTOM") with { Protection = protection });
            findings.Add(new(nextId++, first, end - first, input.Text.Substring(first, end - first), "CUSTOM", Review.ContextSample(input.Text, first, end - first), null, "Ручная отметка", CategoryName: "Ручная отметка", Action: action,
                Required: overlaps.Any(f => f.Required), PolicyStamp: PolicyCatalog.Stamp(getProfile(), getFragments()), Requirements: overlaps.SelectMany(f => f.Requirements ?? []).Distinct().ToArray(),
                Protection: protection, Fragment: overlaps.FirstOrDefault(f => f.Fragment is not null)?.Fragment));
        }
        RefreshMatches(); apply.Enabled = true; ClearResult(); status.Text = "Ручные отметки добавлены.";
    }
    private void SetAll(bool replace)
    {
        if (matches.SelectedItems.Count != 1 || matches.SelectedItems[0].Tag is not ReviewFinding selected) return;
        foreach (var f in findings.Where(f => f.Value == selected.Value)) { if (replace) excluded.Remove(f.Id); else if (!f.Required) excluded.Add(f.Id); }
        RefreshMatches(); ClearResult();
    }
    private void Apply()
    {
        if (working || !apply.Enabled) return;
        try {
            var result = Review.SelectedText(input.Text, findings, excluded, getProfile(), getFragments()); output.Text = result.Text; copy.Enabled = output.TextLength > 0;
            policyReport = result.PolicyReport; showReport.Enabled = policyReport is not null; status.Text = $"Заменено — {result.Count}. {policyReport?.StatusText}";
        } catch (Exception e) { ClearResult(); status.Text = Ui.Message(e, "Не удалось применить решения."); }
    }
}

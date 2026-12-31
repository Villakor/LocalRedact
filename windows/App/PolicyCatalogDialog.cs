using System.Text;
using System.Text.Json;

namespace LocalRedact;

internal sealed class PolicyCatalogDialog : Form
{
    private readonly CheckBox local = new() { AutoSize = true, Text = "Требования пакета", Visible = PolicyCatalog.HasOverlay };
    private CatalogDocument Current => local.Checked ? PolicyCatalog.Document : PolicyCatalog.Baseline;
    private readonly Label info = Ui.Label("");
    private readonly TextBox search = new() { Width = 280, PlaceholderText = "Поиск по названию или номеру" };
    private readonly ComboBox group = new() { Width = 235, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox coverage = new() { Width = 180, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ListView list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false };
    private readonly TextBox detail = Ui.Editor(true);
    internal PolicyCatalogDialog()
    {
        Text = "Классификатор и требования"; Size = new(1060, 730); MinimumSize = new(800, 540); StartPosition = FormStartPosition.CenterParent;
        var layout = Ui.Grid(1, 5); layout.Padding = new Padding(12);
        layout.RowStyles.Add(new(SizeType.AutoSize)); layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 65)); layout.RowStyles.Add(new(SizeType.Percent, 35)); layout.RowStyles.Add(new(SizeType.AutoSize));
        info.MaximumSize = new(1000, 0); layout.Controls.Add(info, 0, 0);
        coverage.Items.AddRange(["Все строки", "Есть правило", "Частично", "Ручная проверка"]); coverage.SelectedIndex = 0;
        group.Items.Add("Все группы");
        group.Items.AddRange(DataClassifier.Groups.Select(g => (object)g.Name).ToArray());
        group.SelectedIndex = 0;
        group.SelectedIndexChanged += (_, _) => RefreshRows();
        layout.Controls.Add(Ui.Flow(Ui.Label("Поиск"), search, group, coverage, local), 0, 1);
        foreach (var (name, width) in new[] { ("Источник", 140), ("Группа", 195), ("Требование", 300), ("Конфиденциальность", 130), ("Обязательность", 150), ("Покрытие", 135) }) list.Columns.Add(name, width);
        layout.Controls.Add(list, 0, 2); layout.Controls.Add(detail, 0, 3);
        var close = Ui.Button("Закрыть", Close); CancelButton = close; layout.Controls.Add(Ui.Flow(Ui.Button("Методы обезличивания", Methods), close), 0, 4); Controls.Add(layout);
        local.CheckedChanged += (_, _) => RefreshRows();
        search.TextChanged += (_, _) => RefreshRows(); coverage.SelectedIndexChanged += (_, _) => RefreshRows();
        list.SelectedIndexChanged += (_, _) => { if (list.SelectedItems.Count == 1 && list.SelectedItems[0].Tag is RequirementDefinition r)
            detail.Text = $"{r.Id} · {r.Section}, строка {r.SourceRow}\r\n{r.Name}\r\n{PolicyCatalog.ObligationTitle(r.Obligation)} · {PolicyCatalog.CoverageTitle(r.Coverage)}\r\n{r.Note}\r\n{DescribeRow(r)}"; };
        RefreshRows(); Methods();
    }
    private string DescribeRow(RequirementDefinition row)
    {
        if (local.Checked) return row.AllowedActions.Length == 0 ? "" : "Методы — " + string.Join(", ", row.AllowedActions);
        var item = DataClassifier.For(row.Id).Items.Single(t=>t.Id==row.Id);
        return (item.Kinds.Length == 0 ? "Требует ручной проверки" : "Тип — " + string.Join(", ", item.Kinds))
            + (item.Fields.Length == 0 ? "" : "\r\nНазвания полей — " + string.Join(", ", item.Fields));
    }
    private void RefreshRows()
    {
        string? filter = coverage.SelectedIndex switch { 1 => "rule", 2 => "partial", 3 => "manual", _ => null };
        string query = search.Text.Trim(); list.BeginUpdate(); list.Items.Clear();
        var doc = Current;
        info.Text = $"{doc.Source} · {doc.Requirements.Length} строк · {doc.Methods.Length} методов.\nФильтры меняют только список. Для проверки обработки используйте предпросмотр.";
        detail.Clear();
        var bindings = doc.Categories.SelectMany(c=>c.Requirements.Select(id=>(id, category:c.Id)))
            .Concat(doc.FieldHints.SelectMany(h=>h.Requirements.Select(id=>(id,category:h.CategoryId))))
            .ToLookup(x=>x.id,x=>x.category);
        foreach (var r in doc.Requirements.Where(r => (filter is null || r.Coverage == filter)))
        {
            var ids = bindings[r.Id].ToHashSet();
            var groups = DataClassifier.Groups.Where(g=>g.Items.Any(t=>ids.Contains(t.Id))).ToArray();
            if (group.SelectedIndex > 0 && !groups.Contains(DataClassifier.Groups[group.SelectedIndex-1])) continue;
            var terms = groups.SelectMany(g=>new[]{g.Name,g.Code}.Concat(g.Items.Where(t=>ids.Contains(t.Id)).SelectMany(t=>t.Fields.Concat(t.Kinds))));
            if (query.Length > 0 && !string.Join(" ",new[]{r.Id,r.Name}.Concat(r.Confidentiality).Concat(terms)).Contains(query,StringComparison.OrdinalIgnoreCase)) continue;
            var item = new ListViewItem(r.Id) { Tag = r }; item.SubItems.AddRange([string.Join(", ",groups.Select(g=>g.Name)),r.Name, string.Join(", ", r.Confidentiality), PolicyCatalog.ObligationTitle(r.Obligation), PolicyCatalog.CoverageTitle(r.Coverage)]); list.Items.Add(item);
        }
        list.EndUpdate();
    }
    private void Methods() => detail.Text = string.Join(Environment.NewLine + Environment.NewLine, Current.Methods.Select(m =>
        $"{m.Source} · {m.Name} · {PolicyCatalog.CoverageTitle(m.Coverage)}\r\n{m.Note}"));
}

internal static class PolicyReportDialog
{
    internal static void Show(IWin32Window owner, PolicyRunReport report)
    {
        using var window = new Form { Text = "Отчёт о проверке", Size = new(920, 680), MinimumSize = new(720, 500), StartPosition = FormStartPosition.CenterParent };
        var layout = Ui.Grid(1, 2); layout.Padding = new Padding(12); layout.RowStyles.Add(new(SizeType.Percent, 100)); layout.RowStyles.Add(new(SizeType.AutoSize));
        var text = Ui.Editor(true); text.Text = PolicyAudit.Describe(report); layout.Controls.Add(text, 0, 0);
        var close = Ui.Button("Закрыть", window.Close); window.CancelButton = close;
        layout.Controls.Add(Ui.Flow(Ui.Button("Сохранить отчёт…", () => {
            using var picker = new SaveFileDialog { Filter = "Текстовый отчёт|*.txt|Подробный отчёт JSON|*.json", FileName = "LocalRedact-report.txt", AddExtension = true };
            if (picker.ShowDialog(window) != DialogResult.OK) return;
            try { File.WriteAllText(picker.FileName, picker.FilterIndex == 2 ? JsonSerializer.Serialize(report, PolicyCatalog.JsonOptions) : text.Text, new UTF8Encoding(true)); }
            catch { Ui.Error(window, "Не удалось сохранить отчёт."); }
        }), close), 0, 1); window.Controls.Add(layout); window.ShowDialog(owner);
    }
}

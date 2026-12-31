namespace LocalRedact;

internal sealed class BlockRulesDialog : Form
{
    private readonly BlockLibrary library;
    private readonly List<BlockRule> rules;
    private readonly ListView list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, CheckBoxes = true, MultiSelect = false };
    private readonly TextBox name = new() { Dock = DockStyle.Fill, MaxLength = 80 }, first = new() { Dock = DockStyle.Fill, MaxLength = 256 }, last = new() { Dock = DockStyle.Fill, MaxLength = 256 };
    private readonly ComboBox category = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
    private readonly Label status = Ui.Status();
    private string? selected;
    private bool refreshing;
    private static readonly (string Kind, string Name)[] Kinds = [("BLOCKUSER", "Общий конфиденциальный блок"), ("BLOCKHR", "Кадровые данные"), ("BLOCKBANK", "Банковские данные"), ("BLOCKLEGAL", "Судебные материалы"), ("BLOCKTECH", "Технические сведения"), ("BLOCKKEY", "Закрытый ключ")];
    internal BlockRulesDialog(BlockLibrary library) {
        this.library = library; rules = library.Rules.Select(r => r with { }).ToList();
        Text = "Свои конфиденциальные блоки"; Size = new(950, 700); MinimumSize = new(780, 560); StartPosition = FormStartPosition.CenterParent;
        var layout = Ui.Grid(1, 5); layout.Padding = new Padding(12); layout.RowStyles.Add(new(SizeType.AutoSize)); layout.RowStyles.Add(new(SizeType.Percent, 100)); for (int i = 2; i < 5; i++) layout.RowStyles.Add(new(SizeType.AutoSize));
        var info = Ui.Label("Каждая граница — отдельная строка целиком. Пробелы по краям и регистр не учитываются. Скрывается всё между границами, включая сами границы. Нет конечной строки — скрывается остаток области с предупреждением. До 32 правил. Они применяются вместе с выбранным шаблоном."); info.MaximumSize = new(880, 0); layout.Controls.Add(info, 0, 0);
        list.Columns.Add("Название", 220); list.Columns.Add("Начальная строка", 270); list.Columns.Add("Конечная строка", 270); layout.Controls.Add(list, 0, 1);
        var editor = Ui.Grid(2, 5); editor.AutoSize = true; editor.ColumnStyles.Add(new(SizeType.AutoSize)); editor.ColumnStyles.Add(new(SizeType.Percent, 100));
        editor.Controls.Add(Ui.Label("Название"), 0, 0); editor.Controls.Add(name, 1, 0); editor.Controls.Add(Ui.Label("Начальная строка"), 0, 1); editor.Controls.Add(first, 1, 1); editor.Controls.Add(Ui.Label("Конечная строка"), 0, 2); editor.Controls.Add(last, 1, 2);
        category.Items.AddRange(Kinds.Select(k => (object)k.Name).ToArray()); category.SelectedIndex = 0; editor.Controls.Add(Ui.Label("Категория"), 0, 3); editor.Controls.Add(category, 1, 3);
        editor.Controls.Add(Ui.Flow(Ui.Button("Добавить / обновить", UpdateRule), Ui.Button("Новое", Clear), Ui.Button("Удалить", () => { if (selected is not null) { rules.RemoveAll(r => r.Id == selected); Clear(); RefreshRows(); } })), 1, 4); layout.Controls.Add(editor, 0, 2);
        status.MaximumSize = new(880, 0); status.Text = library.Error ?? "Правила хранятся локально в BlockRules-v1.json в читаемом виде. Изменения вступят в силу после сохранения."; layout.Controls.Add(status, 0, 3);
        var cancel = Ui.Button("Отмена", Close); CancelButton = cancel;
        layout.Controls.Add(Ui.Flow(Ui.Button("Сохранить правила", () => { try { library.Save(rules); DialogResult = DialogResult.OK; Close(); } catch (Exception e) { status.Text = Ui.Message(e, "Не удалось сохранить правила блоков."); } }), cancel), 0, 4); Controls.Add(layout);
        list.SelectedIndexChanged += (_, _) => { if (list.SelectedItems.Count == 1 && list.SelectedItems[0].Tag is BlockRule r) { selected = r.Id; name.Text = r.Name; first.Text = r.Start; last.Text = r.End; category.SelectedIndex = Math.Max(0, Array.FindIndex(Kinds, k => k.Kind == r.Kind)); } };
        list.ItemChecked += (_, e) => { if (!refreshing && e.Item.Tag is BlockRule r) { int index = rules.FindIndex(x => x.Id == r.Id); if (index >= 0) rules[index] = r with { Enabled = e.Item.Checked }; } };
        RefreshRows();
    }
    private void Clear() { selected = null; name.Clear(); first.Clear(); last.Clear(); category.SelectedIndex = 0; }
    private void RefreshRows() { refreshing = true; list.BeginUpdate(); list.Items.Clear(); foreach (var r in rules) { var item = new ListViewItem(r.Name) { Tag = r, Checked = r.Enabled }; item.SubItems.AddRange([r.Start, r.End]); list.Items.Add(item); } list.EndUpdate(); refreshing = false; }
    private void UpdateRule() {
        try { var r = new BlockRule(selected ?? Guid.NewGuid().ToString("N"), name.Text.Trim(), first.Text.Trim(), last.Text.Trim(), Kinds[category.SelectedIndex].Kind, rules.FirstOrDefault(x => x.Id == selected)?.Enabled ?? true);
            var proposed = rules.Where(x => x.Id != r.Id).Append(r).ToArray(); _ = FragmentCatalog.Snapshot(new("general", proposed)); rules.Clear(); rules.AddRange(proposed); selected = r.Id; RefreshRows(); status.Text = "Изменения подготовлены. Нажмите «Сохранить правила».";
        } catch (Exception e) { status.Text = Ui.Message(e, "Проверьте границы блока."); }
    }
}

using System.Text;

namespace LocalRedact;

internal sealed class DictionaryLibraryDialog : Form
{
    private readonly DictionaryLibrary library;
    private readonly TextBox search = new() { Dock = DockStyle.Fill, PlaceholderText = "Поиск по названию и значениям" };
    private readonly ListView list = new() { Dock = DockStyle.Fill, CheckBoxes = true, View = View.List, MultiSelect = false, HideSelection = false };
    private readonly TextBox name = new() { Dock = DockStyle.Fill, MaxLength = 80, PlaceholderText = "Название словаря" }, values = Ui.Editor();
    private readonly Label status = Ui.Status();
    private bool refreshing;
    private string? selectedId;
    internal DictionaryLibraryDialog(DictionaryLibrary library)
    {
        this.library = library;
        Text = "Мои словари"; Size = new(900, 610); MinimumSize = new(760, 520); StartPosition = FormStartPosition.CenterParent;
        var split = Ui.Grid(2, 1); split.Padding = new Padding(14);
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34)); split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 66)); split.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var left = Ui.Grid(1, 3); left.RowStyles.Add(new RowStyle(SizeType.AutoSize)); left.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Controls.Add(search, 0, 0); left.Controls.Add(list, 0, 1); left.Controls.Add(Ui.Button("Новый словарь", () => { selectedId = null; name.Clear(); values.Clear(); list.SelectedItems.Clear(); }), 0, 2);
        var right = Ui.Grid(1, 6); right.Padding = new Padding(10, 0, 0, 0);
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize)); right.RowStyles.Add(new RowStyle(SizeType.AutoSize)); right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (int i = 3; i < 6; i++) right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.Controls.Add(name, 0, 0); right.Controls.Add(Ui.Label("Одно значение на строку. Общий лимит активных значений — 500."), 0, 1); right.Controls.Add(values, 0, 2);
        var import = Ui.Button("Импорт TXT/CSV…"); import.Click += async (_, _) => await Import();
        right.Controls.Add(Ui.Flow(import, Ui.Button("Экспорт TXT…", Export)), 0, 3);
        right.Controls.Add(Ui.Flow(Ui.Button("Сохранить словарь", Save), Ui.Button("Удалить…", Delete)), 0, 4); status.MaximumSize = new(500, 0); right.Controls.Add(status, 0, 5);
        split.Controls.Add(left, 0, 0); split.Controls.Add(right, 1, 0); Controls.Add(split);
        search.TextChanged += (_, _) => RefreshList();
        list.SelectedIndexChanged += (_, _) => {
            if (refreshing || list.SelectedItems.Count != 1 || list.SelectedItems[0].Tag is not SavedDictionary d) return;
            selectedId = d.Id; name.Text = d.Name; values.Text = string.Join(Environment.NewLine, d.Values); status.Text = "";
        };
        list.ItemChecked += (_, e) => {
            if (refreshing || e.Item.Tag is not SavedDictionary d) return;
            try { library.SetEnabled(d.Id, e.Item.Checked); status.Text = "Изменение сохранено."; }
            catch (Exception error) { status.Text = Ui.Message(error, "Не удалось сохранить выбор."); refreshing = true; e.Item.Checked = library.Dictionaries.FirstOrDefault(v => v.Id == d.Id)?.Enabled ?? false; refreshing = false; }
        };
        status.Text = library.Error ?? "Словари хранятся локально в читаемом виде."; RefreshList();
    }
    private void RefreshList()
    {
        refreshing = true; list.BeginUpdate(); list.Items.Clear();
        foreach (var d in library.Dictionaries.Where(d => search.Text.Length == 0 || d.Name.Contains(search.Text, StringComparison.OrdinalIgnoreCase) || d.Values.Any(v => v.Contains(search.Text, StringComparison.OrdinalIgnoreCase))))
        { var item = new ListViewItem(d.Name) { Tag = d, Checked = d.Enabled, Selected = d.Id == selectedId }; list.Items.Add(item); }
        list.EndUpdate(); refreshing = false;
    }
    private void Save()
    {
        try { selectedId = library.Save(selectedId, name.Text, Redactor.DictionaryLines(values.Text)); status.Text = "Словарь сохранён."; RefreshList(); }
        catch (Exception e) { status.Text = Ui.Message(e, "Не удалось сохранить словарь."); }
    }
    private void Delete()
    {
        if (selectedId is null) return;
        if (MessageBox.Show(this, "Удалить выбранный словарь из локальной библиотеки?", "Удаление словаря", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        try { library.Delete(selectedId); selectedId = null; name.Clear(); values.Clear(); RefreshList(); status.Text = "Словарь удалён."; }
        catch (Exception e) { status.Text = Ui.Message(e, "Не удалось удалить словарь."); }
    }
    private async Task Import()
    {
        using var picker = new OpenFileDialog { Filter = "TXT и CSV|*.txt;*.csv" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            string text = await Task.Run(() => TextInput.Decode(TextFormats.ReadLimited(picker.FileName)).Text);
            if (IsDisposed) return;
            string[] incoming;
            if (Path.GetExtension(picker.FileName).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            { using var dialog = new DictionaryDialog(text, 0, true); if (dialog.ShowDialog(this) != DialogResult.OK) return; incoming = dialog.Values; }
            else incoming = Redactor.DictionaryLines(text);
            var merged = TextFormats.MergeDictionary(values.Text, incoming); values.Text = merged.Text;
            if (name.Text.Length == 0) name.Text = Path.GetFileNameWithoutExtension(picker.FileName);
            status.Text = "Добавлено значений — " + merged.Added + ". Нажмите «Сохранить словарь».";
        }
        catch (Exception e) { if (!IsDisposed) status.Text = Ui.Message(e, "Не удалось импортировать словарь."); }
    }
    private void Export()
    {
        using var picker = new SaveFileDialog { Filter = "TXT|*.txt", FileName = "dictionary.txt" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(picker.FileName, values.Text, new UTF8Encoding(true)); status.Text = "TXT сохранён. Он содержит исходные значения."; }
        catch { status.Text = "Не удалось сохранить TXT."; }
    }
}

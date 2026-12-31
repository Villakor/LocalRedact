namespace LocalRedact;

internal sealed class DictionaryDialog : Form
{
    private readonly string text;
    private readonly ComboBox delimiter;
    private readonly CheckBox header;
    private readonly ComboBox column = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 390 };
    private readonly Label status = Ui.Status();
    private readonly Button add = Ui.Button("Добавить в словарь");
    private TextFormats.DictionaryColumn[] columns = [];
    private int revision;
    public string[] Values { get; private set; } = [];

    public DictionaryDialog(string text, int delimiter, bool header)
    {
        this.text = text;
        this.delimiter = Ui.Delimiters(delimiter);
        this.header = new CheckBox { Text = "Первая строка — заголовки", AutoSize = true, Checked = header };
        Text = "Импорт словаря из CSV";
        ClientSize = new Size(450, 215);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        var layout = Ui.Grid(1, 6);
        layout.Padding = new Padding(12);
        for (var i = 0; i < 6; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(Ui.Flow(Ui.Label("Разделитель"), this.delimiter), 0, 0);
        layout.Controls.Add(this.header, 0, 1);
        layout.Controls.Add(Ui.Label("Столбец со значениями"), 0, 2);
        layout.Controls.Add(column, 0, 3);
        layout.Controls.Add(status, 0, 4);
        var cancel = Ui.Button("Отмена");
        cancel.DialogResult = DialogResult.Cancel;
        layout.Controls.Add(Ui.Flow(add, cancel), 0, 5);
        Controls.Add(layout);
        AcceptButton = add;
        CancelButton = cancel;
        add.Enabled = false;
        add.Click += (_, _) => Confirm();
        Shown += async (_, _) => await Parse();
        this.delimiter.SelectedIndexChanged += async (_, _) => await Parse();
        this.header.CheckedChanged += async (_, _) => await Parse();
        column.SelectedIndexChanged += (_, _) => add.Enabled = column.SelectedIndex >= 0;
    }

    private async Task Parse()
    {
        var token = ++revision;
        var separator = Ui.SelectedDelimiter(delimiter);
        var hasHeader = header.Checked;
        column.Items.Clear();
        add.Enabled = false;
        status.Text = "Чтение столбцов…";
        try
        {
            var parsed = await Task.Run(() => TextFormats.DictionaryColumns(text, separator, hasHeader));
            if (token != revision || IsDisposed) return;
            columns = parsed;
            for (var i = 0; i < columns.Length; i++)
            {
                var title = columns[i].Heading.Replace('\r', ' ').Replace('\n', ' ');
                column.Items.Add(title.Length == 0 ? $"Столбец {i + 1}" : $"{i + 1}. {title}");
            }
            if (columns.Length > 0) column.SelectedIndex = 0;
            status.Text = columns.Length == 0 ? "В CSV нет значений." : "";
        }
        catch (Exception error)
        {
            if (token == revision && !IsDisposed) status.Text = Ui.Message(error, "Не удалось разобрать CSV.");
        }
    }

    private void Confirm()
    {
        if (column.SelectedIndex < 0) return;
        try
        {
            Values = columns[column.SelectedIndex].Validate();
            if (Values.Length == 0) { status.Text = "В выбранном столбце нет значений."; return; }
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (ProcessingException error) { status.Text = error.Message; }
    }
}

namespace LocalRedact;

internal static class Ui
{
    internal const string FileFilter = "Поддерживаемые форматы|*.txt;*.log;*.csv;*.json;*.xlsx;*.doc;*.docx;*.pdf|Все файлы|*.*";
    internal static Control PathRow(Button button, TextBox path)
    {
        var row = Grid(2, 1); row.AutoSize = true;
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.Controls.Add(button, 0, 0); row.Controls.Add(path, 1, 0); return row;
    }
    internal static void OpenFolder(IWin32Window owner, string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { Error(owner, "Не удалось открыть папку результата."); }
    }
    public static TableLayoutPanel Grid(int columns, int rows) =>
        new() { Dock = DockStyle.Fill, ColumnCount = columns, RowCount = rows };
    public static Label Label(string value) =>
        new() { Text = value, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 6) };
    public static Label Status() => Label("");
    public static Button Button(string text, Action? click = null)
    {
        var button = new Button { Text = text, AutoSize = true, Padding = new Padding(5, 1, 5, 1) };
        if (click is not null) button.Click += (_, _) => click();
        return button;
    }
    public static FlowLayoutPanel Flow(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        panel.Controls.AddRange(controls);
        return panel;
    }
    public static TextBox Editor(bool readOnly = false) =>
        new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = readOnly,
                Font = new Font("Consolas", 10), MaxLength = Redactor.MaxInputBytes };
    public static ComboBox Delimiters(int index = 0)
    {
        var picker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 135 };
        picker.Items.AddRange(["Запятая", "Точка с запятой", "Табуляция"]);
        picker.SelectedIndex = Math.Clamp(index, 0, 2);
        return picker;
    }
    public static char SelectedDelimiter(ComboBox control) => control.SelectedIndex switch { 1 => ';', 2 => '\t', _ => ',' };
    public static string Message(Exception error, string fallback) => error switch {
        OperationCanceledException => "Обработка отменена. Подготовленные копии удалены.",
        ProcessingException => error.Message,
        System.Text.RegularExpressions.RegexMatchTimeoutException => "Время поиска совпадений истекло. Разделите крупную запись на части.",
        _ => fallback
    };
    public static void Error(IWin32Window owner, string text) => MessageBox.Show(owner, text, "LocalRedact", MessageBoxButtons.OK, MessageBoxIcon.Warning);
}

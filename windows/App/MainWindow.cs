using System.Diagnostics;

namespace LocalRedact;

internal sealed class MainWindow : Form
{
    private readonly DictionaryLibrary library = new();
    private readonly BlockLibrary blockLibrary = new();
    private readonly ComboBox templates = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 205, AccessibleName = "Шаблон документа" };
    private readonly Dictionary<string, FileReviewDecision> reviews = new(StringComparer.OrdinalIgnoreCase);
    private readonly ListBox sources = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly TextBox destination = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly ComboBox profiles = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300, AccessibleName = "Профиль обработки" };
    private readonly Label profileDescription = Ui.Status();
    private string ProfileId => ((ProcessingProfile)profiles.SelectedItem!).Id;
    private readonly ComboBox delimiter = Ui.Delimiters();
    private readonly CheckBox header = new() { Text = "Первая строка CSV и XLSX — заголовки", AutoSize = true, Checked = true };
    private readonly CheckBox reversible = new() { Text = "Сохранить карту обратимых замен", AutoSize = true };
    private readonly TextBox restorePassword = new() { UseSystemPasswordChar = true, Width = 205, PlaceholderText = "Пароль от 8 символов", AccessibleName = "Пароль восстановления", MaxLength = 1024, Enabled = false };
    private readonly TextBox report = Ui.Editor(true), dictionary = Ui.Editor();
    private readonly Label dictionaryStatus = Ui.Status(), reviewStatus = Ui.Status();
    private readonly Button run = Ui.Button("Обезличить и проверить"), reveal = Ui.Button("Открыть результат");
    private readonly ProgressPanel progress = new();
    private readonly System.Windows.Forms.Timer draftTimer = new() { Interval = 500 };
    private readonly List<Control> fileInputs = [];
    private readonly TextReviewPanel textPanel;
    private readonly TablesPanel tablesPanel;
    private bool tableBusy;
    private readonly RestorePanel restorePanel = new();
    private Control dictionaryPanel = null!;
    private string? resultsFolder;
    private bool working;
    private Task activeFiles = Task.CompletedTask;
    private bool closeRequested, readyToClose;
    internal MainWindow()
    {
        Text = Community.Title + " · " + RulePackage.Status; AutoScaleMode = AutoScaleMode.Dpi;
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen; Size = new(1260, 850); MinimumSize = new(880, 570);
        Shown += (_, _) => {
            var area = Screen.FromControl(this).WorkingArea;
            MinimumSize = new(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
            int width = Math.Min(Width, area.Width), height = Math.Min(Height, area.Height);
            Bounds = new(area.Left + (area.Width - width) / 2, area.Top + (area.Height - height) / 2, width, height);
        };
        Font = SystemFonts.MessageBoxFont ?? new Font("Segoe UI", 9);
        profiles.DisplayMember = nameof(ProcessingProfile.Name);
        profiles.Items.AddRange(PolicyCatalog.Profiles.Cast<object>().ToArray()); profiles.SelectedIndex = 0;
        templates.DisplayMember = nameof(FragmentTemplate.Name); templates.Items.AddRange(FragmentCatalog.Templates.Cast<object>().ToArray()); templates.SelectedIndex = 0;
        textPanel = new(Effective, () => ProfileId, SelectedFragments);
        tablesPanel = new(Effective, () => ProfileId, SelectedFragments, value => { tableBusy=value; foreach(var c in fileInputs)c.Enabled=!value;dictionaryPanel.Enabled=!value;RefreshProfile();RefreshRun(); });
        var split = Ui.Grid(2, 1); split.Padding = new Padding(12);
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 74)); split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26));
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var tabs = new TabControl { Dock = DockStyle.Fill };
        foreach (var (title, content) in new (string, Control)[] { ("Файлы", FileControls()), ("Вставить текст", textPanel), ("Таблицы", tablesPanel), ("Восстановить данные", restorePanel) })
        { var page = new TabPage(title) { Padding = new Padding(8) }; page.Controls.Add(content); tabs.TabPages.Add(page); }
        split.Controls.Add(tabs, 0, 0); dictionaryPanel = DictionaryControls(); split.Controls.Add(dictionaryPanel, 1, 0); var outer = Ui.Grid(1, 3);
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize)); outer.RowStyles.Add(new RowStyle(SizeType.AutoSize)); outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var guide = Ui.Button("Быстрый старт", () => { using var dialog = new CommunityGuide(); dialog.ShowDialog(this); });
        var blocksButton = Ui.Button("Свои блоки…", () => { using var dialog = new BlockRulesDialog(blockLibrary); if (dialog.ShowDialog(this) == DialogResult.OK) { InvalidateDecisions(); RefreshProfile(); } });
        outer.Controls.Add(Ui.Flow(Ui.Label("Профиль обработки"), profiles, Ui.Label("Шаблон"), templates, blocksButton, guide, Ui.Button("Классификатор…", () => { using var dialog = new PolicyCatalogDialog(); dialog.ShowDialog(this); })), 0, 0);
        profileDescription.MaximumSize = new(1080, 0); outer.Controls.Add(profileDescription, 0, 1); outer.Controls.Add(split, 0, 2); Controls.Add(outer);
        fileInputs.Add(profiles); fileInputs.Add(templates); fileInputs.Add(blocksButton);
        templates.SelectedIndexChanged += (_, _) => { InvalidateDecisions(); RefreshProfile(); };
        profiles.SelectedIndexChanged += (_, _) => { InvalidateDecisions(); if (PolicyCatalog.GetProfile(ProfileId).DefaultAction is "shape" or "shapeFirst") reversible.Checked = true; RefreshProfile(); };
        RefreshProfile();
        dictionary.Text = library.Draft; dictionaryStatus.Text = library.Error ?? "";
        dictionary.TextChanged += (_, _) => { draftTimer.Stop(); draftTimer.Start(); InvalidateDecisions(); };
        draftTimer.Tick += (_, _) => { draftTimer.Stop(); SaveDraft(); };
        delimiter.SelectedIndexChanged += (_, _) => InvalidateDecisions(); header.CheckedChanged += (_, _) => InvalidateDecisions();
        reversible.CheckedChanged += (_, _) => { restorePassword.Enabled = reversible.Checked && !working; if (!reversible.Checked) restorePassword.Clear(); RefreshRun(); };
        restorePassword.TextChanged += (_, _) => RefreshRun();
        run.Click += async (_, _) => { activeFiles = RunFiles(); await activeFiles; };
        reveal.Click += (_, _) => { if (resultsFolder is not null) Ui.OpenFolder(this, resultsFolder); };
        sources.DoubleClick += async (_, _) => { if (sources.SelectedItem is string path && File.Exists(path)) await ReviewFile(path); };
        FormClosing += async (_, e) => {
            if (readyToClose) return;
            progress.Cancel(); tablesPanel.CancelWork(); restorePanel.CancelWork(); textPanel.CancelWork(); draftTimer.Stop(); SaveDraft();
            if (!working && !restorePanel.IsWorking && !tablesPanel.IsWorking) return;
            e.Cancel = true;
            if (closeRequested) return;
            closeRequested = true;
            await Task.WhenAll(activeFiles, restorePanel.WaitForWork(),tablesPanel.WaitForWork());
            if (!IsDisposed) { readyToClose = true; Close(); }
        };
        reveal.Enabled = false; RefreshRun();
    }
    private void RefreshProfile()
    {
        var profile = PolicyCatalog.GetProfile(ProfileId); profileDescription.Text = profile.Description + "\r\nШаблон: " + ((FragmentTemplate)templates.SelectedItem!).Description;
        if (!profile.AllowRestoration) { reversible.Checked = false; restorePassword.Clear(); }
        reversible.Enabled = !working && !tableBusy && profile.AllowRestoration; restorePassword.Enabled = !working && !tableBusy && reversible.Checked && profile.AllowRestoration;
    }
    private FragmentSettings SelectedFragments() { if (blockLibrary.Error is not null) throw new ProcessingException(blockLibrary.Error); return FragmentCatalog.Snapshot(new(((FragmentTemplate)templates.SelectedItem!).Id, blockLibrary.Rules)); }
    private string[] Effective() => library.Effective(dictionary.Text);
    private void SaveDraft()
    {
        try { library.SaveDraft(dictionary.Text); dictionaryStatus.Text = "Рабочий словарь сохранён. Включено словарей — " + library.Dictionaries.Count(d => d.Enabled); }
        catch (Exception e) { dictionaryStatus.Text = Ui.Message(e, "Не удалось сохранить рабочий словарь."); }
    }
    private void InvalidateDecisions() { reviews.Clear(); reviewStatus.Text = "Файлов с решениями — 0"; textPanel.InvalidateFindings(); tablesPanel.InvalidatePreview(); }
    private Control FileControls()
    {
        var layout = Ui.Grid(1, 10);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 30));
        for (int i = 2; i < 9; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 70));
        layout.Controls.Add(Ui.Label("Файлы и папки · TXT, LOG, CSV, JSON, XLSX, DOC, DOCX, PDF"), 0, 0);
        layout.Controls.Add(sources, 0, 1); fileInputs.Add(sources);
        var add = Ui.Button("Добавить файлы…", SelectFiles); var folder = Ui.Button("Добавить папку…", SelectFolder);
        var clear = Ui.Button("Очистить", () => { sources.Items.Clear(); reviews.Clear(); RefreshRun(); });
        var preview = Ui.Button("Просмотреть файл…"); preview.Click += async (_, _) => await ChooseReview();
        var actions = Ui.Flow(add, folder, clear, preview); layout.Controls.Add(actions, 0, 2); fileInputs.Add(actions);
        var target = Ui.PathRow(Ui.Button("Папка сохранения…", SelectDestination), destination); layout.Controls.Add(target, 0, 3); fileInputs.Add(target);
        var csv = Ui.Flow(Ui.Label("Разделитель CSV"), delimiter, header); layout.Controls.Add(csv, 0, 4); fileInputs.Add(csv);
        var recovery = Ui.Flow(reversible, restorePassword); layout.Controls.Add(recovery, 0, 5); fileInputs.Add(recovery);
        reviewStatus.Text = "Файлов с решениями — 0"; layout.Controls.Add(reviewStatus, 0, 6);
        layout.Controls.Add(Ui.Flow(run, reveal), 0, 7); layout.Controls.Add(progress, 0, 8); layout.Controls.Add(report, 0, 9);
        return layout;
    }
    private Control DictionaryControls()
    {
        var layout = Ui.Grid(1, 5); layout.Padding = new Padding(8, 6, 0, 0);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(Ui.Label("Рабочий словарь"), 0, 0); layout.Controls.Add(Ui.Label("Одно значение на строку. Сохраняется автоматически."), 0, 1);
        dictionary.AccessibleName = "Рабочий словарь"; layout.Controls.Add(dictionary, 0, 2);
        var import = Ui.Button("Импорт…"); import.Click += async (_, _) => await ImportDictionary();
        var manage = Ui.Button("Мои словари…", () => { SaveDraft(); using var dialog = new DictionaryLibraryDialog(library); dialog.ShowDialog(this); InvalidateDecisions(); dictionaryStatus.Text = library.Error ?? $"Включено словарей — {library.Dictionaries.Count(d => d.Enabled)}"; });
        layout.Controls.Add(Ui.Flow(manage, import, Ui.Button("Пакет…", ManagePackage), Ui.Button("ИИ-помощник…", ShowModel)), 0, 3);
        dictionaryStatus.MaximumSize = new(270, 0); layout.Controls.Add(dictionaryStatus, 0, 4); return layout;
    }
    private void ManagePackage()
    {
        using var dialog = new Form {
            Text = "Пакет правил", StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(12)
        };
        var layout = Ui.Grid(1, 3);
        layout.AutoSize = true;
        layout.Controls.Add(Ui.Label(RulePackage.Status), 0, 0);
        layout.Controls.Add(Ui.Label("Новые правила начнут действовать после перезапуска."), 0, 1);
        var install = Ui.Button("Выбрать JSON…");
        var remove = Ui.Button("Отключить");
        var cancel = Ui.Button("Отмена");
        install.DialogResult = DialogResult.Yes;
        remove.DialogResult = DialogResult.No;
        cancel.DialogResult = DialogResult.Cancel;
        dialog.CancelButton = cancel;
        layout.Controls.Add(Ui.Flow(install, remove, cancel), 0, 2);
        dialog.Controls.Add(layout);
        var choice = dialog.ShowDialog(this);
        if (choice == DialogResult.Cancel) return;
        try
        {
            if (choice == DialogResult.Yes)
            {
                using var picker = new OpenFileDialog { Filter = "Пакет правил (*.json)|*.json" };
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                RulePackage.Install(picker.FileName);
            }
            else RulePackage.Remove();
            Text = Community.Title + " · До перезапуска — " + RulePackage.Status;
            MessageBox.Show(this, "Перезапустите программу для применения изменений. До этого действуют прежние правила.");
        }
        catch { Ui.Error(this, "Не удалось изменить пакет. Проверьте формат и доступ к файлу."); }
    }
    private void AddSources(IEnumerable<string> paths)
    { foreach (var path in paths) if (!sources.Items.Cast<string>().Contains(path, StringComparer.OrdinalIgnoreCase)) sources.Items.Add(path); RefreshRun(); }
    private void SelectFiles()
    {
        using var picker = new OpenFileDialog { Multiselect = true, Filter = Ui.FileFilter, Title = "Выберите файлы" };
        if (picker.ShowDialog(this) == DialogResult.OK) AddSources(picker.FileNames);
    }
    private void SelectFolder()
    { using var picker = new FolderBrowserDialog { Description = "Исходная папка", UseDescriptionForTitle = true }; if (picker.ShowDialog(this) == DialogResult.OK) AddSources([picker.SelectedPath]); }
    private void SelectDestination()
    { using var picker = new FolderBrowserDialog { Description = "Папка сохранения", UseDescriptionForTitle = true }; if (picker.ShowDialog(this) == DialogResult.OK) { destination.Text = picker.SelectedPath; RefreshRun(); } }
    private async Task ChooseReview()
    { using var picker = new OpenFileDialog { Filter = Ui.FileFilter }; if (picker.ShowDialog(this) == DialogResult.OK) await ReviewFile(picker.FileName); }
    private Task ReviewFile(string path)
    {
        try
        {
            var options = new BatchOptions(Effective(), Ui.SelectedDelimiter(delimiter), header.Checked, ProfileId: ProfileId, Fragments: SelectedFragments());
            using var dialog = new FileReviewDialog(path, options, reviews.GetValueOrDefault(Path.GetFullPath(path)));
            if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Decision is { } decision)
            {
                reviews[Path.GetFullPath(path)] = decision;
                bool covered = sources.Items.Cast<string>().Any(s => string.Equals(s, path, StringComparison.OrdinalIgnoreCase) ||
                    Directory.Exists(s) && Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(s)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
                if (!covered) AddSources([path]);
                reviewStatus.Text = "Файлов с решениями — " + reviews.Count;
            }
        }
        catch (Exception e) { Ui.Error(this, Ui.Message(e, "Не удалось открыть просмотр файла.")); }
        return Task.CompletedTask;
    }
    private void RefreshRun() => run.Enabled = !working && !tableBusy && sources.Items.Count > 0 && destination.Text.Length > 0 && (!reversible.Checked || restorePassword.Text.Length >= 8);
    private async Task RunFiles()
    {
        if (!run.Enabled) return;
        BatchOptions options;
        try { options = new(Effective(), Ui.SelectedDelimiter(delimiter), header.Checked, reversible.Checked ? restorePassword.Text : null, new Dictionary<string, FileReviewDecision>(reviews, StringComparer.OrdinalIgnoreCase), ProfileId, SelectedFragments()); }
        catch (Exception e) { Ui.Error(this, Ui.Message(e, "Проверьте словари.")); return; }
        var selected = sources.Items.Cast<string>().ToArray(); var target = destination.Text;
        working = true; tablesPanel.Enabled=false; foreach (var c in fileInputs) c.Enabled = false; dictionaryPanel.Enabled = false;
        reveal.Enabled = false; resultsFolder = null; report.Text = "Обработка файлов…"; RefreshRun();
        var control = progress.Start();
        try
        {
            var result = await Task.Run(() => Batch.Run(selected, target, options, control));
            if (IsDisposed) return;
            resultsFolder = result.Directory; report.Text = result.Report; reveal.Enabled = true;
            if (options.RestorePassword is not null) restorePassword.Clear();
        }
        catch (Exception e) { if (!IsDisposed) report.Text = Ui.Message(e, "Не удалось обработать файлы или записать отчёт."); }
        finally { working = false; if (!IsDisposed) { tablesPanel.Enabled=true; progress.Stop(); foreach (var c in fileInputs) c.Enabled = true; dictionaryPanel.Enabled = true; RefreshProfile(); RefreshRun(); } }
    }
    private async Task ImportDictionary()
    {
        using var picker = new OpenFileDialog { Filter = "TXT и CSV|*.txt;*.csv" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            string text = await Task.Run(() => TextInput.Decode(TextFormats.ReadLimited(picker.FileName)).Text);
            if (IsDisposed) return;
            if (Path.GetExtension(picker.FileName).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            { using var dialog = new DictionaryDialog(text, delimiter.SelectedIndex, header.Checked); if (dialog.ShowDialog(this) == DialogResult.OK) AddDictionary(dialog.Values); }
            else AddDictionary(Redactor.DictionaryLines(text));
        }
        catch (Exception e) { if (!IsDisposed) dictionaryStatus.Text = Ui.Message(e, "Не удалось импортировать словарь."); }
    }
    private void AddDictionary(IEnumerable<string> values)
    { var merged = TextFormats.MergeDictionary(dictionary.Text, values); dictionary.Text = merged.Text; dictionaryStatus.Text = "Добавлено значений — " + merged.Added; }
    private void ShowModel()
    { using var dialog = new ModelDialog(); if (dialog.ShowDialog(this) == DialogResult.OK) try { AddDictionary(dialog.Values); } catch (Exception e) { dictionaryStatus.Text = Ui.Message(e, "Не удалось добавить значения."); } }
    protected override void Dispose(bool disposing) { if (disposing) draftTimer.Dispose(); base.Dispose(disposing); }
}

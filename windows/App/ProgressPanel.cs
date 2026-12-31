namespace LocalRedact;

internal sealed class ProgressPanel : UserControl
{
    private readonly Label stage = Ui.Status();
    private readonly Label details = Ui.Status();
    private readonly ProgressBar bar = new() { Dock = DockStyle.Fill, Height = 16, Maximum = 1000 };
    private readonly Button cancel = Ui.Button("Отменить");
    private CancellationTokenSource? cancellation;
    private int generation;
    private readonly bool countRecords;
    internal ProgressPanel(bool countRecords = false)
    {
        this.countRecords = countRecords;
        Dock = DockStyle.Top; AutoSize = true; Visible = false;
        var layout = Ui.Grid(2, 3); layout.AutoSize = true;
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (int i = 0; i < 3; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(stage, 0, 0); layout.Controls.Add(cancel, 1, 0);
        layout.Controls.Add(bar, 0, 1); layout.SetColumnSpan(bar, 2);
        layout.Controls.Add(details, 0, 2); layout.SetColumnSpan(details, 2);
        Controls.Add(layout);
        cancel.Click += (_, _) => Cancel();
    }
    internal WorkControl Start()
    {
        cancellation?.Dispose(); cancellation = new();
        int id = ++generation;
        Visible = true; cancel.Enabled = true; cancel.Text = "Отменить";
        stage.Text = "Подготовка…"; details.Text = ""; bar.Style = ProgressBarStyle.Marquee;
        var progress = new Progress<WorkProgress>(p => {
            if (IsDisposed || id != generation) return;
            stage.Text = cancellation?.IsCancellationRequested == true ? "Завершение текущей операции…" : p.Stage;
            bar.Style = p.Total > 0 ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
            if (p.Total > 0) bar.Value = (int)Math.Clamp(p.Completed * 1000.0 / p.Total, 0, 1000);
            details.Text = (p.SavedFiles is { } saved ? $"Подготовлено файлов — {saved}. " : "") +
                (p.Total > 0 ? countRecords ? $"Записей: {p.Completed} из {p.Total}" : $"{p.Completed / 1048576.0:0.0} из {p.Total / 1048576.0:0.0} МиБ" : "");
        });
        return new(cancellation.Token, ((IProgress<WorkProgress>)progress).Report);
    }
    internal void Cancel()
    {
        cancellation?.Cancel(); cancel.Enabled = false; cancel.Text = "Остановка…";
        stage.Text = "Завершение текущей операции…";
    }
    internal void Stop() { generation++; Visible = false; cancellation?.Dispose(); cancellation = null; }
    protected override void Dispose(bool disposing) { if (disposing) { cancellation?.Cancel(); cancellation?.Dispose(); } base.Dispose(disposing); }
}

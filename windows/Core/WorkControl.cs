namespace LocalRedact;

public sealed record WorkProgress(string Stage, long Completed = 0, long Total = 0, int? SavedFiles = null);

public sealed class WorkControl(CancellationToken cancellationToken = default, Action<WorkProgress>? update = null)
{
    private long lastUpdate;
    private int savedFiles = -1;
    public CancellationToken Token => cancellationToken;
    public void Check() => cancellationToken.ThrowIfCancellationRequested();
    public void SetSavedFiles(int count) => savedFiles = count;
    public void Report(string stage, long completed = 0, long total = 0, bool force = false)
    {
        Check();
        long now = Environment.TickCount64;
        if (!force && now - lastUpdate < 120) return;
        lastUpdate = now;
        update?.Invoke(new(stage, completed, total, savedFiles < 0 ? null : savedFiles));
    }
}

internal static class AppStorage
{
    internal static string? TestRoot { get; set; }
    internal static string Root => TestRoot ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalRedactCommunity");
}

namespace LocalRedact;

public static class Community
{
    public const string Title = "LocalRedact Community " + PolicyCatalog.EngineVersion;
    public const string Sample = "Контакт: demo@example.test\r\nIP: 192.0.2.17\r\nДолжность: Инженер";
    public static string Demo()
    {
        var findings = Review.TextFindings(Sample, []);
        return Review.SelectedText(Sample, findings, new HashSet<int>()).Text;
    }
}

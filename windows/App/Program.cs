namespace LocalRedact;

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        ApplicationConfiguration.Initialize();
        try
        {
            _ = RulePackage.Status;
            _ = PolicyCatalog.Document;
            _ = OrganizationDictionary.Entries.Count;
        }
        catch (Exception)
        {
            if (MessageBox.Show("Не удалось загрузить правила. Обработка остановлена. Удалить локальную копию пакета? Затем запустите программу снова.", "LocalRedact Community", MessageBoxButtons.YesNo, MessageBoxIcon.Error, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                try { RulePackage.Remove(); } catch { MessageBox.Show("Не удалось удалить пакет."); }
            return;
        }
        Application.Run(new MainWindow());
    }
}

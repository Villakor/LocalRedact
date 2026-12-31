namespace LocalRedact;

public static class DocConverter
{
    private const string Profile = """
        <?xml version="1.0" encoding="UTF-8"?>
        <oor:items xmlns:oor="http://openoffice.org/2001/registry">
          <item oor:path="/org.openoffice.Office.Common/Security/Scripting">
            <prop oor:name="DisableMacrosExecution" oor:op="fuse"><value>true</value></prop>
            <prop oor:name="DisableActiveContent" oor:op="fuse"><value>true</value></prop>
            <prop oor:name="MacroSecurityLevel" oor:op="fuse"><value>3</value></prop>
          </item>
          <item oor:path="/org.openoffice.Office.Writer/Content/Update">
            <prop oor:name="Link" oor:op="fuse"><value>2</value></prop>
            <prop oor:name="Field" oor:op="fuse"><value>false</value></prop>
          </item>
        </oor:items>
        """;

    public static string? FindLibreOffice()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var roots = new[] {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        return roots.Where(root => root.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(root => Path.Combine(root, "LibreOffice", "program", "soffice.com"))
            .FirstOrDefault(File.Exists);
    }

    public static FileResult Transform(byte[] input, Redactor redactor, string executable)
    {
        var directory = Directory.CreateTempSubdirectory("LocalRedact-doc-").FullName;
        const string failure = "LibreOffice не смог преобразовать DOC с оформлением. " + LegacyWord.WordInstructions;
        try
        {
            var profile = Path.Combine(directory, "profile");
            var user = Directory.CreateDirectory(Path.Combine(profile, "user")).FullName;
            File.WriteAllText(Path.Combine(user, "registrymodifications.xcu"), Profile);
            var source = Path.Combine(directory, "source.doc");
            var target = Path.Combine(directory, "source.docx");
            File.WriteAllBytes(source, input);
            ExternalTool.Run(executable,
                ["-env:UserInstallation=" + new Uri(profile + Path.DirectorySeparatorChar).AbsoluteUri,
                 "--headless", "--nologo", "--nodefault", "--norestore", "--convert-to", "docx:Office Open XML Text",
                 "--outdir", directory, source],
                directory, TimeSpan.FromMinutes(2), 0, failure, cancellationToken: redactor.Control?.Token ?? default);
            if (!File.Exists(target) || new FileInfo(target).Length == 0) throw new ProcessingException(failure);
            var converted = Office.Word(TextFormats.ReadLimited(target), redactor);
            return converted with
            {
                Notes = ["DOC преобразован через LibreOffice. Вёрстка зависит от совместимости исходного документа и доступных шрифтов.",
                         .. converted.Notes ?? []]
            };
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace LocalRedact;

public sealed record FileResult(byte[] Bytes, IReadOnlyList<string>? Unverified = null, IReadOnlyList<string>? Notes = null);
public sealed record BatchResult(string Directory, string Report, PolicyRunReport? PolicyReport = null);
public sealed record BatchOptions(string[] Dictionary, char Delimiter = ',', bool Header = true,
                                  string? RestorePassword = null, IReadOnlyDictionary<string, FileReviewDecision>? Reviews = null,
                                  string ProfileId = PolicyCatalog.BasicProfileId, FragmentSettings? Fragments = null);

public static class Batch
{
    private static readonly HashSet<string> Supported = [".txt", ".log", ".csv", ".json", ".xlsx", ".docx", ".doc", ".pdf"];

    public static BatchResult Run(IEnumerable<string> sources, string destination, BatchOptions options, WorkControl? control = null)
    {
        string[] selected = sources.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length == 0) throw new ProcessingException("Выберите файлы или папки.");
        var target = Path.GetFullPath(destination);
        if (!Directory.Exists(target)) throw new ProcessingException("Папка сохранения недоступна.");
        var actualTarget = ResolveDirectory(target);
        foreach (var source in selected.Where(Directory.Exists))
        {
            var relative = Path.GetRelativePath(ResolveDirectory(source), actualTarget);
            if (relative == "." || !Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ProcessingException("Выберите папку сохранения за пределами исходных папок.");
        }

        var profile = PolicyCatalog.GetProfile(options.ProfileId);
        var password = options.RestorePassword;
        if (password is not null && !profile.AllowRestoration) throw new ProcessingException("Выбранный профиль не допускает создание карты восстановления.");
        if (password is not null) RestoreStore.ValidatePassword(password);
        var batchId = password is null ? null : Guid.NewGuid().ToString("N");
        var redactor = new Redactor(options.Dictionary, batchId, profile.Id, options.Fragments) { Control = control };
        var final = Path.Combine(target, "LocalRedact-" + Guid.NewGuid().ToString("N"));
        var root = WorkFiles.Staging(final);
        string? createdMap = null;
        bool finished = false;
        control?.SetSavedFiles(0);
        var manifests = new List<RestoreManifest>();
        int files = 0, folders = 0, skipped = 0, errors = 0, partial = 0, saved = 0;
        var report = new List<string>();
        var policyFiles = new List<PolicyFileReport>();
        try
        {
            foreach (var source in selected) Visit(source, root, 0);
            report.Insert(0, $"Сохранено файлов — {saved} · частично проверено — {partial} · ошибок — {errors} · пропущено элементов — {skipped}");
            report.Insert(1, "Проверка охватывает включённые правила и словарь.");
            if (batchId is not null)
            {
                report.Insert(2, redactor.SavedOriginals.Count > 0
                    ? "Карта обратимых замен сохранена отдельно от файлов. Распознанные секреты и специальные данные карт в нее не включены. Сохраняйте метки целиком."
                    : "Карта восстановления не создана: в сохранённых файлах нет обратимых замен.");
            }
            var policy = PolicyAudit.Run(profile.Id, policyFiles, errors, skipped, redactor.Fragments);
            var text = PolicyAudit.Describe(policy) + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, report);
            File.WriteAllText(Path.Combine(root, "report.txt"), text, new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(root, "report.json"), JsonSerializer.Serialize(policy, PolicyCatalog.JsonOptions), new UTF8Encoding(false));
            control?.Report("Сохранение карты и отчёта", force: true);
            if (batchId is not null && redactor.SavedOriginals.Count > 0)
                createdMap = RestoreStore.Save(batchId, redactor.SavedOriginals, password!, manifests, redactor.SavedAliases);
            control?.Report("Завершение и сохранение результатов", force: true);
            control?.Check();
            WorkFiles.Publish(root, final); finished = true;
            return new(final, text, policy);
        }
        finally
        {
            if (!finished) { RestoreStore.DeleteDirectory(root); if (createdMap is not null) RestoreStore.DeleteFile(createdMap); }
        }

        void Visit(string source, string folder, int depth)
        {
            string? label = null;
            string? temporary = null;
            try
            {
                control?.Check();
                var attributes = File.GetAttributes(source);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) { skipped++; return; }
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    if (depth >= 64) throw new ProcessingException("Глубина вложенности превышает 64 папки.");
                    string childFolder = Path.Combine(folder, $"folder-{++folders:0000}");
                    Directory.CreateDirectory(childFolder);
                    foreach (var child in Directory.EnumerateFileSystemEntries(source).Order(StringComparer.OrdinalIgnoreCase))
                        Visit(child, childFolder, depth + 1);
                    return;
                }

                var extension = Path.GetExtension(source).ToLowerInvariant();
                if (!Supported.Contains(extension)) { skipped++; return; }
                label = $"file-{++files:0000}" + (extension == ".doc" ? ".docx" : extension);
                if (batchId is not null && extension == ".pdf")
                {
                    skipped++;
                    report.Add($"{label} — пропущен. Для PDF используйте обычное обезличивание.");
                    return;
                }
                redactor.BeginFile();
                var decision = options.Reviews?.GetValueOrDefault(Path.GetFullPath(source));
                Review.ValidateDecision(decision, profile.Id, options.Fragments);
                redactor.ConfigureReview(decision?.Excluded, decision?.Added);
                var before = new Dictionary<string, int>(redactor.Counts);
                var output = Path.Combine(folder, label);
                FileResult result;
                if (Streaming.IsText(extension))
                {
                    Streaming.Redact(source, output, redactor, options, decision, control);
                    result = new([]);
                }
                else
                {
                    control?.Report("Обработка · " + Path.GetFileName(source), force: true);
                    if (new FileInfo(source).Length > Redactor.MaxInputBytes)
                        throw new ProcessingException($"Формат {extension.ToUpperInvariant()} поддерживает файлы до 16 МиБ. TXT, LOG и CSV обрабатываются потоком.");
                    var input = TextFormats.ReadLimited(source);
                    if (decision is not null && decision.Fingerprint != Review.Fingerprint(input))
                        throw new ProcessingException("Файл изменился после просмотра. Выполните просмотр повторно.");
                    result = ProcessBytes(input, extension, redactor, options);
                    control?.Check();
                    temporary = output + ".tmp";
                    File.WriteAllBytes(temporary, result.Bytes);
                    File.Move(temporary, output);
                    temporary = null;
                }
                var observedUnverified = redactor.Audit.Snapshot().Unverified;
                if (observedUnverified.Length > 0)
                    result = result with { Unverified = (result.Unverified ?? []).Concat(observedUnverified).Distinct().ToArray() };
                redactor.RecordSavedFile();
                saved++;
                control?.SetSavedFiles(saved);
                var relative = Path.GetRelativePath(root, output);
                if (batchId is not null) { string? hash = null; if (FormatShapes.IsShape(profile.DefaultAction)) { using var stream = File.OpenRead(output); hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream)); } manifests.Add(redactor.Manifest(relative, hash)); }
                var delta = redactor.Counts.OrderBy(kv => kv.Key).Select(kv =>
                    (kv.Key, Count: kv.Value - before.GetValueOrDefault(kv.Key))).Where(kv => kv.Count > 0)
                    .Select(kv => $"{kv.Key} {kv.Count}").ToArray();
                string details = delta.Length == 0 ? "совпадений по правилам нет" : string.Join(", ", delta);
                if (result.Unverified is { Count: > 0 })
                {
                    partial++;
                    report.Add($"{relative} — частично проверено, {details}. Оставленные элементы могут содержать исходные данные.");
                    report.AddRange(result.Unverified.Select(v => "  • " + v));
                }
                else report.Add($"{relative} — проверено, {details}.");
                if (decision is not null) report.Add($"  • Решения просмотра применены. Оставлено значений — {decision.Excluded.Count}. Ручных правил — {decision.Added.Length}.");
                if (result.Notes is not null) report.AddRange(result.Notes.Select(v => "  • " + v));
                policyFiles.Add(redactor.Audit.Snapshot(relative, result.Unverified, result.Notes));
            }
            catch (Exception exception) when (exception is ProcessingException or IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
            {
                errors++;
                var reason = exception switch
                {
                    ProcessingException => exception.Message,
                    RegexMatchTimeoutException => "Время поиска совпадений истекло.",
                    _ => "Ошибка чтения, проверки или записи."
                };
                report.Add($"{label ?? "Элемент"} — пропущен. {reason}");
                policyFiles.Add(new(label ?? "Элемент", "needsReview", PolicyAudit.StatusText("needsReview"), [], [], [reason], []));
            }
            finally
            {
                if (temporary is not null) try { File.Delete(temporary); } catch (IOException) { }
            }
        }
    }

    private static string ResolveDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        if (info.Parent is null) return info.FullName;
        var resolved = new DirectoryInfo(Path.Combine(ResolveDirectory(info.Parent.FullName), info.Name));
        return resolved.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? resolved.ResolveLinkTarget(true)?.FullName ?? resolved.FullName
            : resolved.FullName;
    }

    internal static FileResult ProcessBytes(byte[] input, string extension, Redactor redactor, BatchOptions options)
    {
        redactor.Control?.Check();
        return extension switch {
            ".xlsx" => Office.Workbook(input, redactor, options.Header),
            ".docx" => Office.Word(input, redactor),
            ".doc" => DocConverter.FindLibreOffice() is { } converter ? DocConverter.Transform(input, redactor, converter) : LegacyWord.Transform(input, redactor),
            ".pdf" => Pdf.Transform(input, redactor),
            ".txt" or ".log" or ".csv" or ".json" => TransformText(input, extension, redactor, options),
            _ => throw new ProcessingException("Формат файла не поддерживается.")
        };
    }
    private static FileResult TransformText(byte[] input, string extension, Redactor redactor, BatchOptions options)
    {
        var original = TextInput.Decode(input);
        redactor.Context = extension == ".json" ? Review.JsonContext(original.Text) : EntityContext.FromTexts([original.Text]);
        string Transform(string value, bool verify) => extension switch
        {
            ".csv" => TextFormats.Csv(value, options.Delimiter, options.Header, redactor, verify),
            ".json" => TextFormats.Json(value, redactor, verify),
            _ => redactor.Plain(value, verify)
        };
        var output = Transform(original.Text, false);
        _ = Transform(TextInput.Decode(original.Encode(output)).Text, true);
        return new(original.Encode(extension == ".json" ? redactor.DisplayJson(output) : redactor.Display(output)));
    }
}

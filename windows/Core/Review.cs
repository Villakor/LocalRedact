using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalRedact;

public sealed record ReviewFinding(int Id, int Start, int Length, string Value, string Kind, string Context, string? Entity, string Reason,
    string? CategoryId = null, string? CategoryName = null, string Action = "identifier", bool Required = false, string? PolicyStamp = null, string[]? Requirements = null, string? Protection = null, FragmentTag? Fragment = null);
public sealed record FileReviewDecision(string Fingerprint, HashSet<string> Excluded, string[] Added, string? PolicyStamp = null);
public sealed record FileReview(string Path, string Fingerprint, List<ReviewFinding> Findings, string[] Issues, PolicyRunReport? PolicyReport = null);
public sealed record TextRedaction(string Text, int Count, PolicyRunReport? PolicyReport = null);

public static class Review
{
    public static string Fingerprint(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string ContextSample(string text, int start, int length) => text[Math.Max(0, start - 55)..Math.Min(text.Length, start + length + 55)];
    internal static string MatchReason(string kind) => kind switch {
        "EMAIL" => "Формат электронной почты", "PHONE" => "Формат телефона", "NAME" => "Имя, ФИО или инициалы",
        "ORG" => "Название организации или юридическая форма", "IP" => "Формат IP-адреса", "MAC" => "Формат MAC-адреса",
        "URL" or "DOMAIN" => "Адрес сайта или домен", "CUSTOM" => "Пользовательский словарь или ручная отметка", _ => "Чувствительное поле"
    };
    private static ReviewFinding Finding(string text, PlannedFinding item, int id)
    {
        var d = item.Detection;
        return new(id, d.Start, d.Length, text.Substring(d.Start, d.Length), d.Kind, ContextSample(text, d.Start, d.Length), d.EntityKey,
            d.Reason, d.Category.Id, d.Category.Name, item.Action, item.Locked, null, d.Category.Requirements, d.Category.Protection, d.Fragment);
    }
    public static List<ReviewFinding> TextFindings(string text, string[] literals, string? profileId = null, FragmentSettings? fragments = null)
    {
        if (Encoding.UTF8.GetByteCount(text) > Redactor.MaxInputBytes) throw new ProcessingException("Размер текста превышает 16 МиБ.");
        var engine = new Redactor(literals, null, profileId, fragments) { Context = EntityContext.FromTexts([text]) };
        var plan = engine.CreatePlan(text);
        return plan.Findings.Select((f, i) => Finding(text, f, i) with { PolicyStamp = plan.PolicyStamp }).ToList();
    }
    public static TextRedaction SelectedText(string input, IReadOnlyList<ReviewFinding> findings, IReadOnlySet<int> excluded, string? profileId = null, FragmentSettings? fragments = null)
    {
        var profile = PolicyCatalog.GetProfile(profileId);
        fragments = FragmentCatalog.Snapshot(fragments);
        string stamp = PolicyCatalog.Stamp(profile.Id, fragments);
        if (findings.Any(f => f.PolicyStamp is not null && f.PolicyStamp != stamp)) throw new ProcessingException("Профиль изменился после просмотра. Повторите поиск.");
        if (findings.Any(f => f.Required && excluded.Contains(f.Id))) throw new ProcessingException("В выбранном профиле обязательную категорию нельзя исключить.");
        var ordered = findings.OrderBy(f => f.Start).ToArray(); int previousEnd = 0;
        if (ordered.Select(f => f.Id).Distinct().Count() != ordered.Length) throw new ProcessingException("Повторяющиеся решения просмотра. Повторите поиск.");
        foreach (var f in ordered) {
            if (f.Start < previousEnd || f.Start < 0 || f.Length < 1 || f.Start > input.Length - f.Length || input.Substring(f.Start, f.Length) != f.Value)
                throw new ProcessingException("Текст изменился после просмотра или отметки пересекаются. Повторите поиск.");
            previousEnd = f.Start + f.Length;
        }
        var included = ordered.Where(f => !excluded.Contains(f.Id)).ToArray();
        var probe = new Redactor([], null, profile.Id, fragments) { Context = EntityContext.FromTexts([input]) };
        var autoPlan = probe.CreatePlan(input);
        var automatic = autoPlan.Findings.Select((f, i) => Finding(input, f, i)).Where(f => f.Required || f.Protection is not null).ToArray();
        if (profile.EnforceRequired || automatic.Any(f => f.Fragment is not null))
        {
            var required = automatic.Where(f => f.Required);
            int selectedIndex = 0;
            foreach (var r in required)
            {
                int cursor = r.Start;
                while (selectedIndex < included.Length && included[selectedIndex].Start + included[selectedIndex].Length <= cursor) selectedIndex++;
                for (int j = selectedIndex; j < included.Length && included[j].Start <= cursor; j++) cursor = Math.Max(cursor, included[j].Start + included[j].Length);
                if (cursor < r.Start + r.Length) throw new ProcessingException("Не все обязательные совпадения включены в обработку. Повторите поиск.");
            }
        }
        var sequence = new LabelSequence(); var shapeValues = new FormatShapes(); var audit = new PolicyAudit(profile.Id, fragments);
        foreach (var issue in autoPlan.FragmentScan?.Issues ?? []) audit.AddUnverified(issue);
        var output = new StringBuilder(input.Length); int offset = 0, count = 0, protectedIndex = 0;
        foreach (var f in ordered)
        {
            var category = PolicyCatalog.Classify(f.Kind);
            if (f.CategoryId is not null) category = category with { Id = f.CategoryId, Name = f.CategoryName ?? category.Name, Requirements = f.Requirements ?? category.Requirements, Protection = f.Protection };
            while (protectedIndex < automatic.Length && automatic[protectedIndex].Start + automatic[protectedIndex].Length <= f.Start) protectedIndex++;
            var protectedOverlaps = new List<ReviewFinding>();
            for (int j = protectedIndex; j < automatic.Length && automatic[j].Start < f.Start + f.Length; j++) protectedOverlaps.Add(automatic[j]);
            category = category with {
                Protection = protectedOverlaps.Select(a => a.Protection).Append(category.Protection).Aggregate((string?)null, PolicyCatalog.StrongerProtection),
                Requirements = category.Requirements.Concat(protectedOverlaps.SelectMany(a => a.Requirements ?? [])).Distinct().ToArray()
            };
            category = category with { Confidentiality = category.Requirements.SelectMany(id => PolicyCatalog.Requirement(id).Confidentiality).Distinct().ToArray() };
            string action = PolicyCatalog.Action(profile, f.Kind, category);
            var fragment = f.Fragment ?? protectedOverlaps.FirstOrDefault(a => a.Fragment is not null)?.Fragment;
            var planned = new PlannedFinding(new(f.Start, f.Length, f.Kind, category, f.Entity, f.Reason, fragment), action, !excluded.Contains(f.Id), f.Required, "Вставленный текст · позиция " + (f.Start + 1));

            if (f.Start < offset || f.Start < 0 || f.Length < 1 || f.Start + f.Length > input.Length || input.Substring(f.Start, f.Length) != f.Value)
                throw new ProcessingException("Текст изменился после просмотра или отметки пересекаются. Повторите поиск.");
            if (!planned.Included) { audit.Record(planned); continue; }
            string? shaped = null;
            if (FormatShapes.IsShape(action)) { var generated = shapeValues.Get(f.Value, f.Kind, action == "shapeFirst"); shaped = generated.Value; if (shaped is null) { action = "constant"; audit.AddUnverified(generated.Reason!); } }
            audit.Record(planned with { Action = action });
            string replacement = shaped ?? (action == "panMask" ? FormatShapes.PanMask(f.Value) : action == "zero" ? "" : action == "constant" ? PolicyCatalog.Removed : '<' + sequence.Label(f.Value, f.Kind, f.Entity, l => input.Contains('<' + l + '>', StringComparison.Ordinal)) + '>');
            if (fragment is not null) replacement = FragmentCatalog.KeepLineBreaks(f.Value, fragment.Start ? replacement : "");
            output.Append(input, offset, f.Start - offset).Append(replacement); offset = f.Start + f.Length; count++;
        }
        return new(output.Append(input, offset, input.Length - offset).ToString(), count, PolicyAudit.Run(profile.Id, [audit.Snapshot()], fragments: fragments));
    }
    public static void ValidateDecision(FileReviewDecision? decision, string? profileId, FragmentSettings? fragments = null)
    {
        if (decision is null) return;
        string id = PolicyCatalog.GetProfile(profileId).Id;
        if (decision.PolicyStamp is null ? (id != PolicyCatalog.BasicProfileId || !FragmentCatalog.IsDefault(fragments)) : decision.PolicyStamp != PolicyCatalog.Stamp(id, fragments))
            throw new ProcessingException("Профиль или каталог изменился после просмотра. Выполните просмотр повторно.");
    }
    public static FileReview File(string path, BatchOptions options, string[]? added = null, WorkControl? control = null)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        var engine = new Redactor(options.Dictionary, null, options.ProfileId, options.Fragments) { Control = control };
        engine.ConfigureReview(added: added); var seen = new Dictionary<string, int>(StringComparer.Ordinal); var findings = new List<ReviewFinding>();
        engine.ObservePlan = (text, item) => {
            string value = text.Substring(item.Detection.Start, item.Detection.Length);
            if (!seen.TryGetValue(value, out int index)) {
                seen[value] = findings.Count;
                findings.Add(Finding(text, item, findings.Count) with { PolicyStamp = PolicyCatalog.Stamp(engine.Profile.Id, engine.Fragments) });
            } else if (item.Locked || item.Detection.Category.Protection is not null) {
                findings[index] = findings[index] with { Required = findings[index].Required || item.Locked, Fragment = findings[index].Fragment ?? item.Detection.Fragment,
                    Protection = PolicyCatalog.StrongerProtection(findings[index].Protection, item.Detection.Category.Protection),
                    Action = PolicyCatalog.Action(engine.Profile, findings[index].Kind, item.Detection.Category with { Protection = PolicyCatalog.StrongerProtection(findings[index].Protection, item.Detection.Category.Protection) }),
                    Requirements = (findings[index].Requirements ?? []).Concat(item.Detection.Category.Requirements).Distinct().ToArray() };
            }
        };
        string fingerprint; string[] issues;
        if (Streaming.IsText(extension))
        {
            string directory = Path.Combine(Path.GetTempPath(), "LocalRedact-review-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
            try { fingerprint = Streaming.Redact(path, Path.Combine(directory, "preview" + extension), engine, options, null, control); issues = []; }
            finally { RestoreStore.DeleteDirectory(directory); }
        }
        else
        {
            control?.Report("Просмотр · " + Path.GetFileName(path), force: true);
            var bytes = TextFormats.ReadLimited(path); var result = Batch.ProcessBytes(bytes, extension, engine, options); fingerprint = Fingerprint(bytes);
            issues = (result.Unverified ?? []).Concat(result.Notes ?? []).ToArray();
        }
        var report = PolicyAudit.Run(engine.Profile.Id, [engine.Audit.Snapshot(unverified: issues)], fragments: engine.Fragments) with {
            Scope = "Предварительный поиск до применения решений пользователя. Итоговый отчет создается при сохранении файлов. " +
                "Проверка охватывает реализованные правила профиля и не подтверждает полноту защиты."
        };
        return new(path, fingerprint, findings, issues, report);
    }
    internal static EntityContext JsonContext(string text)
    {
        try { using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 256 }); return EntityContext.FromTexts(Strings(document.RootElement)); }
        catch (JsonException) { throw new ProcessingException("Некорректный JSON."); }
        static IEnumerable<string> Strings(JsonElement e) => e.ValueKind switch {
            JsonValueKind.String => [e.GetString()!], JsonValueKind.Array => e.EnumerateArray().SelectMany(Strings),
            JsonValueKind.Object => e.EnumerateObject().SelectMany(p => Strings(p.Value)), _ => []
        };
    }
}

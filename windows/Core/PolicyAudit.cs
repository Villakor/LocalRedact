using System.Text;

namespace LocalRedact;

public sealed record CategoryAudit(string CategoryId, string Name, string[] Confidentiality, string[] Requirements,
    string Action, long Count, string[] Locations)
{
    public string GroupCode => DataClassifier.For(CategoryId).Code;
}
public sealed record FragmentAudit(string RuleId, string Name, long Starts, long Segments, string[] Locations);
public sealed record FieldGap(string CategoryId, string Name, string[] Requirements, bool Required, long Count, string[] Locations, string Reason)
{
    public string GroupCode => DataClassifier.For(CategoryId).Code;
}
public sealed record PolicyFileReport(string Output, string Status, string StatusText, CategoryAudit[] Categories,
    FieldGap[] UnprocessedFields, string[] Unverified, string[] Notes, FragmentAudit[]? Fragments = null);
public sealed record PolicyRunReport(int SchemaVersion, string EngineVersion, string ProfileId, string ProfileName, string PolicyStamp,
    string CatalogVersion, string CatalogHash, string SourceStatus, string Status, string StatusText,
    string Scope, RequirementDefinition[] Coverage, MethodDefinition[] Methods, PolicyFileReport[] Files, long Errors, long Skipped, string? TemplateId = null, string? TemplateName = null, string? TemplateStamp = null, int CustomRules = 0)
{
    public int ClassifierVersion => DataClassifier.Version;
    public GroupSummary[] Groups => DataClassifier.Summarize(Files.SelectMany(f => f.Categories));
}

public sealed class PolicyAudit
{
    private sealed class Counter(ClassifiedCategory category, string action)
    {
        internal ClassifiedCategory Category = category;
        internal string Action = action;
        internal long Count;
        internal SortedSet<string> Locations = new(StringComparer.Ordinal);
    }
    private sealed class Gap(FieldHint hint)
    {
        internal FieldHint Hint = hint;
        internal long Count;
        internal SortedSet<string> Reasons = new(StringComparer.Ordinal);
        internal SortedSet<string> Locations = new(StringComparer.Ordinal);
    }
    private readonly Dictionary<string, Counter> counters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Gap> gaps = new(StringComparer.Ordinal);
    private bool raster;
    private readonly HashSet<string> observedUnverified = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Name, long Starts, long Segments, SortedSet<string> Places)> fragmentCounts = new(StringComparer.Ordinal);
    public void AddUnverified(string issue) { if (observedUnverified.Count < 50) observedUnverified.Add(issue); }
    public ProcessingProfile Profile { get; }
    public FragmentSettings Fragments { get; }
    public PolicyAudit(string? profileId = null, FragmentSettings? fragments = null) { Profile = PolicyCatalog.GetProfile(profileId); Fragments = FragmentCatalog.Snapshot(fragments); }
    private static void Location(SortedSet<string> list, string location) { if (list.Count < 50) list.Add(location); }
    public void Record(PlannedFinding finding, bool pdf = false)
    {
        if (finding.Detection.Fragment is { } tag) {
            if (!fragmentCounts.TryGetValue(tag.RuleId, out var entry)) entry = (tag.Name, 0, 0, new SortedSet<string>(StringComparer.Ordinal));
            Location(entry.Places, finding.Location); fragmentCounts[tag.RuleId] = (entry.Name, entry.Starts + (tag.Start ? 1 : 0), entry.Segments + 1, entry.Places);
        }
        string action = finding.Included ? pdf ? "pdfMask" : finding.Action : "leave";
        var category = finding.Detection.Category; string key = category.Id + ':' + action;
        if (!counters.TryGetValue(key, out var counter)) counters[key] = counter = new(category, action);
        counter.Category = counter.Category with {
            Requirements = counter.Category.Requirements.Concat(category.Requirements).Distinct().ToArray(),
            Confidentiality = counter.Category.Confidentiality.Concat(category.Confidentiality).Distinct().ToArray(),
            Required = counter.Category.Required || category.Required
        };
        counter.Count++; foreach (var place in finding.Location.Split("; ", StringSplitOptions.RemoveEmptyEntries)) Location(counter.Locations, place);
        raster |= pdf;
    }
    public void ObserveField(ProcessingPlan plan)
    {
        if (!plan.HasValue || PolicyCatalog.Hint(plan.Field) is not { } hint) return;
        // A single full-value replacement, including an explicit literal, handles the observed field.
        // Partial matches inside an unsupported field do not establish coverage of the entire value.
        var full = plan.Findings.FirstOrDefault(f => f.Included && f.Detection.Start == 0 && f.Detection.Length == plan.Length);
        bool methodGap = full is not null && Profile.ReferenceAudit && hint.Requirements.Select(PolicyCatalog.Requirement)
            .Any(r => r.AllowedActions.Length > 0 && !r.AllowedActions.Contains(full.Action));
        if (full is not null && !methodGap) return;
        if (!gaps.TryGetValue(hint.CategoryId, out var gap)) gaps[hint.CategoryId] = gap = new(hint);
        gap.Reasons.Add(methodGap ? "Значение заменено, но требуемый источником метод для этого поля пока не реализован." : "Нет подтверждения обработки всего значения поля.");
        gap.Count++; Location(gap.Locations, plan.Findings.FirstOrDefault()?.Location ?? CurrentLocation);
    }
    public string CurrentLocation { get; set; } = "Текст";
    public PolicyFileReport Snapshot(string output = "", IReadOnlyList<string>? unverified = null, IReadOnlyList<string>? notes = null)
    {
        unverified = (unverified ?? []).Concat(observedUnverified).Distinct().ToArray();
        var categories = counters.Values.OrderBy(c => c.Category.Id, StringComparer.Ordinal).ThenBy(c => c.Action, StringComparer.Ordinal)
            .Select(c => new CategoryAudit(c.Category.Id, c.Category.Name, c.Category.Confidentiality, c.Category.Requirements, c.Action, c.Count, c.Locations.ToArray())).ToArray();
        var fields = gaps.Values.OrderBy(g => g.Hint.CategoryId, StringComparer.Ordinal).Select(g => new FieldGap(g.Hint.CategoryId,
            string.Join(" / ", g.Hint.Requirements.Select(PolicyCatalog.Requirement).Select(r => r.Name).Distinct()), g.Hint.Requirements,
            g.Hint.Requirements.Any(id => PolicyCatalog.Requirement(id).Obligation == "required"), g.Count, g.Locations.ToArray(), string.Join(" ", g.Reasons))).ToArray();
        bool required = fields.Any(f => f.Required) || categories.Any(c => c.Action == "leave" && Profile.EnforceRequired && c.Requirements.Any(id => PolicyCatalog.Requirement(id).Obligation == "required"));
        bool manual = FormatShapes.IsShape(Profile.DefaultAction) || Profile.ReferenceAudit || fields.Length > 0 || unverified?.Count > 0 || categories.Any(c => c.Action == "leave");
        string status = required ? "incompleteRequired" : manual ? "needsReview" : "completedInScope";
        var extra = (notes ?? []).ToList();
        if (raster) extra.Add("В PDF счетчики категорий отражают срабатывания поиска. Текстовый слой и OCR могут находить одни и те же данные.");
        return new(output, status, StatusText(status), categories, fields, (unverified ?? []).ToArray(), extra.ToArray(), fragmentCounts.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new FragmentAudit(p.Key, p.Value.Name, p.Value.Starts, p.Value.Segments, p.Value.Places.ToArray())).ToArray());
    }
    public static string StatusText(string status) => status switch {
        "incompleteRequired" => "Есть необработанные обязательные категории",
        "needsReview" => "Требуется ручная проверка",
        _ => "Обработка в пределах выбранного профиля завершена"
    };
    public static PolicyRunReport Run(string? profileId, IEnumerable<PolicyFileReport> files, long errors = 0, long skipped = 0, FragmentSettings? fragments = null)
    {
        var selection = FragmentCatalog.Snapshot(fragments); var template = FragmentCatalog.Get(selection.TemplateId);
        var profile = PolicyCatalog.GetProfile(profileId); var rows = files.ToArray();
        string status = rows.Any(f => f.Status == "incompleteRequired") ? "incompleteRequired" :
            profile.ReferenceAudit || errors > 0 || skipped > 0 || rows.Any(f => f.Status == "needsReview") ? "needsReview" : "completedInScope";
        return new(1, PolicyCatalog.EngineVersion, profile.Id, profile.Name, PolicyCatalog.Stamp(profile.Id, selection), PolicyCatalog.Document.Version,
            PolicyCatalog.CatalogHash, PolicyCatalog.Document.SourceStatus, status, StatusText(status),
            "Специальные данные карт и секреты обрабатываются необратимо, даже при включенной карте восстановления. Обнуление означает очистку до пустого значения. Проверка охватывает реализованные правила выбранного профиля. Статус не подтверждает полноту защиты или разрешение передачи внешнему сервису.",
            PolicyCatalog.Document.Requirements, PolicyCatalog.Document.Methods, rows, errors, skipped, template.Id, template.Name, FragmentCatalog.Stamp(selection), (selection.CustomRules ?? []).Count(r => r.Enabled));
    }
    public static string Describe(PolicyRunReport report)
    {
        var lines = new List<string> { report.StatusText, "Профиль — " + report.ProfileName,
            "Каталог — " + report.CatalogVersion + " · движок — " + report.EngineVersion,
            "SHA-256 каталога — " + report.CatalogHash, "Правила действуют в пределах выбранного профиля.", report.Scope };
        lines.Add("Шаблон — " + report.TemplateName + " · пользовательских правил — " + report.CustomRules);
        if (report.ProfileId == "strict") lines.Add("Обязательность части строк требует уточнения. Неподдержанные категории и методы не проверены автоматически.");
        int rule = report.Coverage.Count(r => r.Coverage == "rule"), partial = report.Coverage.Count(r => r.Coverage == "partial"), manual = report.Coverage.Count(r => r.Coverage == "manual");
        lines.Add($"Покрытие {report.Coverage.Length} строк перечня — есть правило {rule}, частично {partial}, ручная проверка {manual}. Это характеристика правил, а не число найденных данных.");
        lines.Add("Методы — " + string.Join("; ", report.Methods.Select(m => m.Name + ": " + PolicyCatalog.CoverageTitle(m.Coverage))));
        if (report.Groups.Length > 0) lines.Add("Срабатывания по группам данных");
        foreach (var g in report.Groups)
            lines.Add($"  {g.Name} ({g.Code}) · обработано {g.Processed} · оставлено {g.Left}");
        foreach (var file in report.Files)
        {
            lines.Add(""); lines.Add((file.Output.Length == 0 ? "Вставленный текст" : file.Output) + " — " + file.StatusText);
            foreach (var c in file.Categories)
                lines.Add($"  {c.GroupCode} · {c.Name} · {PolicyCatalog.ActionTitle(c.Action)} · срабатываний {c.Count}" +
                    (c.Confidentiality.Length > 0 ? " · " + string.Join(", ", c.Confidentiality) : "") +
                    (c.Requirements.Length > 0 ? " · " + string.Join(", ", c.Requirements) : "") +
                    (c.Locations.Length > 0 ? " · " + string.Join("; ", c.Locations) : ""));
            foreach (var b in file.Fragments ?? []) lines.Add($"  ФРАГМЕНТ · {b.Name} · {b.RuleId} · начал блоков {b.Starts}, обработанных частей {b.Segments} · " + string.Join("; ", b.Locations));
            foreach (var f in file.UnprocessedFields)
                lines.Add("  ОБРАБОТКА ПОЛЯ НЕ ПОДТВЕРЖДЕНА · " + f.Name + $" · наблюдений {f.Count}" + (f.Required ? " · обязательно" : " · обязательность требует уточнения или решения организации") +
                    " · " + string.Join(", ", f.Requirements) + " · " + string.Join("; ", f.Locations) + " · " + f.Reason);
            lines.AddRange(file.Unverified.Select(v => "  НЕПРОВЕРЕННАЯ ОБЛАСТЬ · " + v));
            lines.AddRange(file.Notes.Select(v => "  " + v));
        }
        lines.Add(""); lines.Add("В отчете нет исходных найденных значений. Показаны первые 50 мест каждого типа; счетчики учитывают все срабатывания.");
        return string.Join(Environment.NewLine, lines);
    }
}

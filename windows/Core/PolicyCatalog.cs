using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalRedact;

public sealed record RequirementDefinition(string Id, string Section, int SourceRow, string Name, string[] Confidentiality,
    string Obligation, string Coverage, string Note, string[] AllowedActions);
public sealed record CategoryDefinition(string Id, string Name, string[] Kinds, string[] Requirements, string[] FieldAliases, string? Protection = null);
public sealed record FieldRuleDefinition(string Kind, string[] Aliases, string LabelPattern, string Mode);
public sealed record FieldHint(string CategoryId, string[] Requirements, string[] Aliases);
public sealed record MethodDefinition(string Id, string Name, string Source, string Coverage, string Note);
public sealed record CatalogDocument(int SchemaVersion, string Version, string Source, string SourceStatus, string CoverageMeaning,
    RequirementDefinition[] Requirements, CategoryDefinition[] Categories, FieldHint[] FieldHints, MethodDefinition[] Methods, FieldRuleDefinition[]? FieldRules = null);
public sealed record ProcessingProfile(string Id, string Name, string Description, string DefaultAction, Dictionary<string, string> Overrides,
    bool AllowRestoration, bool EnforceRequired, bool ReferenceAudit);
internal sealed record ProfileDocument(int SchemaVersion, string Version, ProcessingProfile[] Profiles);
public sealed record ClassifiedCategory(string Id, string Name, string[] Confidentiality, string[] Requirements, bool Required, string? Protection = null);

public static class PolicyCatalog
{
    public const string EngineVersion = "1.0.0-rc.2";
    public const string BasicProfileId = "basic-identifiers";
    public const string Removed = "<REMOVED>";
    public static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true
    };
    private static readonly byte[] CatalogBytes = Resource("LocalRedact.Policy.catalog.json"), ProfileBytes = Resource("LocalRedact.Policy.profiles.json");
    public static CatalogDocument Baseline { get; } = JsonSerializer.Deserialize<CatalogDocument>(CatalogBytes, JsonOptions) ?? throw new ProcessingException("Каталог требований недоступен.");
    public static CatalogDocument Document { get; } = RulePackage.Apply(Baseline);
    public static bool HasOverlay => !ReferenceEquals(Baseline, Document);
    private static readonly ProfileDocument ProfileData = JsonSerializer.Deserialize<ProfileDocument>(ProfileBytes, JsonOptions) ?? throw new ProcessingException("Профили недоступны.");
    public static IReadOnlyList<ProcessingProfile> Profiles => ProfileData.Profiles;
    public static string CatalogHash { get; } = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Document, JsonOptions)));
    public static string ProfileHash { get; } = Convert.ToHexStringLower(SHA256.HashData(ProfileBytes));
    private static readonly Dictionary<string, RequirementDefinition> RequirementsById = Document.Requirements.ToDictionary(r => r.Id, StringComparer.Ordinal);
    private static readonly Dictionary<string, CategoryDefinition> ByKind = Document.Categories.SelectMany(c => c.Kinds.Select(k => (k, c))).ToDictionary(v => v.k, v => v.c, StringComparer.Ordinal);
    private static readonly Dictionary<string, CategoryDefinition> ByField = Document.Categories.SelectMany(c => c.FieldAliases.Select(k => (k, c)))
        .ToDictionary(v => SensitiveNumbers.NormalizeField(v.k), v => v.c, StringComparer.Ordinal);
    private static readonly Dictionary<string, FieldHint> Hints = Document.FieldHints.SelectMany(h => h.Aliases.Select(k => (k, h)))
        .ToDictionary(v => SensitiveNumbers.NormalizeField(v.k), v => v.h, StringComparer.Ordinal);
    static PolicyCatalog()
    {
        DataClassifier.Validate(Baseline);
        if (Document.SchemaVersion != 1 || ProfileData.SchemaVersion != 1 || string.IsNullOrWhiteSpace(Document.Version) ||
            Document.SourceStatus != "draft" || Document.Requirements.Length == 0 || Document.Categories.Length == 0 ||
            Document.Categories.Select(c => c.Id).Distinct().Count() != Document.Categories.Length ||
            ProfileData.Profiles.Select(p => p.Id).Distinct().Count() != ProfileData.Profiles.Length)
            throw new ProcessingException("Некорректная версия каталога или профилей.");
        foreach (var r in Document.Requirements)
            if (r.Obligation is not ("required" or "optional" or "unspecified") || r.Coverage is not ("rule" or "partial" or "manual") ||
                string.IsNullOrWhiteSpace(r.Id) || r.SourceRow < 1) throw new ProcessingException("Некорректное требование каталога.");
        foreach (var reference in Document.Categories.SelectMany(c => c.Requirements).Concat(Document.FieldHints.SelectMany(h => h.Requirements)))
            if (!RequirementsById.ContainsKey(reference)) throw new ProcessingException("В каталоге неизвестная ссылка на требование.");
        foreach (var c in Document.Categories)
            if (c.Protection is not (null or "irreversible" or "clear")) throw new ProcessingException("Неизвестное ограничение обработки категории.");
        foreach (var r in Document.FieldRules ?? [])
            if (!ByKind.ContainsKey(r.Kind) || r.Mode is not ("atom" or "line" or "header" or "date") || string.IsNullOrWhiteSpace(r.LabelPattern))
                throw new ProcessingException("Некорректное правило поля.");
        foreach (var profile in Profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name) ||
                profile.Overrides.Keys.Any(k => !ByKind.ContainsKey(k)) ||
                new[] { profile.DefaultAction }.Concat(profile.Overrides.Values).Any(a => a is not ("identifier" or "constant" or "zero" or "shape" or "shapeFirst" or "panMask")) ||
                profile.AllowRestoration && profile.DefaultAction is not ("identifier" or "shape" or "shapeFirst"))
                throw new ProcessingException("Профиль содержит неподдерживаемый способ обработки.");
        }
        _ = GetProfile(BasicProfileId);
    }
    private static byte[] Resource(string name)
    {
        using var stream = typeof(PolicyCatalog).Assembly.GetManifestResourceStream(name) ?? throw new ProcessingException("Встроенный каталог недоступен.");
        using var output = new MemoryStream(); stream.CopyTo(output); return output.ToArray();
    }
    public static ProcessingProfile GetProfile(string? id = null) => Profiles.FirstOrDefault(p => p.Id == (id ?? BasicProfileId))
        ?? throw new ProcessingException("Выбранный профиль обработки не поддерживается.");
    public static string Stamp(string? id = null, FragmentSettings? fragments = null) => string.Join(':', EngineVersion, DataClassifier.Hash, RulePackage.Stamp, GetProfile(id).Id, Document.Version, ProfileData.Version, CatalogHash, ProfileHash, FragmentCatalog.Stamp(fragments));
    public static RequirementDefinition Requirement(string id) => RequirementsById[id];
    public static FieldHint? Hint(string? field) => field is null ? null : Hints.GetValueOrDefault(SensitiveNumbers.NormalizeField(field));
    public static ClassifiedCategory Classify(string kind, string? field = null)
    {
        CategoryDefinition? category = null;
        if (field is not null) ByField.TryGetValue(SensitiveNumbers.NormalizeField(field), out category);
        var byKind = ByKind.GetValueOrDefault(kind);
        category ??= byKind ?? ByKind["VALUE"];
        if (ProtectionRank(byKind?.Protection) > ProtectionRank(category.Protection)) category = byKind!;
        var requirements = category.Requirements.Select(Requirement).ToArray();
        return new(category.Id, category.Name, requirements.SelectMany(r => r.Confidentiality).Distinct().Order(StringComparer.Ordinal).ToArray(),
            category.Requirements.ToArray(), requirements.Any(r => r.Obligation == "required"), category.Protection);
    }
    public static int ProtectionRank(string? protection) => protection switch { "clear" => 2, "irreversible" => 1, _ => 0 };
    public static string? StrongerProtection(string? first, string? second) => ProtectionRank(first) >= ProtectionRank(second) ? first : second;
    public static string Action(ProcessingProfile profile, string kind, ClassifiedCategory category) => category.Protection switch {
        "clear" => "zero", "irreversible" => "constant", _ => FormatShapes.IsShape(profile.DefaultAction) && category.Id == "payment.pan" ? "panMask" : profile.Overrides.GetValueOrDefault(kind, profile.DefaultAction)
    };
    public static string StricterField(string first, string second) {
        var a = Classify(Redactor.FieldKind(first), first); var b = Classify(Redactor.FieldKind(second), second);
        return ProtectionRank(b.Protection) > ProtectionRank(a.Protection) || ProtectionRank(a.Protection) == ProtectionRank(b.Protection) && b.Required && !a.Required ? second : first;
    }
    public static string CoverageTitle(string coverage) => coverage switch { "rule" => "Есть правило", "partial" => "Частично", _ => "Ручная проверка" };
    public static string ObligationTitle(string value) => value switch { "required" => "Обязательно", "optional" => "По решению организации", _ => "Требует уточнения" };
    public static string ActionTitle(string value) => value switch { "identifier" => "Идентификатор", "constant" => "Необратимая константа", "zero" => "Очистка до пустого значения", "shape" => "Синтетическая форма", "shapeFirst" => "Форма с первым символом", "panMask" => "Маска PAN, последние 4 цифры", "pdfMask" => "Растровая маска PDF", "leave" => "Ручное исключение", _ => "Не обработано" };
}

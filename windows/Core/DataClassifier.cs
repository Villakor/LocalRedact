using System.Security.Cryptography;
using System.Text.Json;

namespace LocalRedact;

public sealed record DataTypeDefinition(string Id, string Name, string[] Kinds, string[] Fields);
public sealed record DataGroup(string Code, string Name, DataTypeDefinition[] Items);
public sealed record GroupSummary(string Code, string Name, long Processed, long Left);

public static class DataClassifier
{
    private sealed record Catalog(int Version, DataGroup[] Groups);
    private static readonly Dictionary<string,DataGroup> Index = new(StringComparer.Ordinal);
    public static IReadOnlyList<DataGroup> Groups { get; }
    public static string Hash { get; }
    public static int Version { get; }

    static DataClassifier()
    {
        using var stream = typeof(DataClassifier).Assembly.GetManifestResourceStream("LocalRedact.classifier.json")
            ?? throw new InvalidDataException("Нет классификатора.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        byte[] bytes = buffer.ToArray();
        Hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var catalog = JsonSerializer.Deserialize<Catalog>(bytes, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
            ?? throw new InvalidDataException();
        Version = catalog.Version;
        Groups = catalog.Groups;
        if (Version != 1 || Groups.Count != 11 || Groups.Select(g => g.Code).Distinct().Count() != Groups.Count)
            throw new InvalidDataException("Некорректная версия классификатора.");
        foreach (var group in Groups)
            foreach (var item in group.Items) Index.Add(item.Id,group);
    }

    internal static void Validate(CatalogDocument baseline)
    {
        var items = Groups.SelectMany(g => g.Items).ToDictionary(i => i.Id);
        if (!items.Keys.ToHashSet().SetEquals(baseline.Requirements.Select(r => r.Id)))
            throw new InvalidDataException("Классификатор и каталог не согласованы.");
        foreach (var c in baseline.Categories)
        {
            var item = items[c.Id];
            if (item.Name != c.Name || !item.Fields.SequenceEqual(c.FieldAliases) || c.Kinds.Except(item.Kinds).Any())
                throw new InvalidDataException("Проверьте привязки полей классификатора.");
        }
    }

    public static DataGroup For(string categoryId) => Index[categoryId];
    public static string Title(ReviewFinding finding)
    {
        var group = For(finding.CategoryId ?? PolicyCatalog.Classify(finding.Kind).Id);
        string name = finding.CategoryName ?? finding.Kind;
        return name == group.Name ? name : group.Name + " · " + name;
    }
    public static GroupSummary[] Summarize(IEnumerable<CategoryAudit> categories) =>
        categories.GroupBy(c => For(c.CategoryId)).OrderBy(g => g.Key.Code,StringComparer.Ordinal)
            .Select(g => new GroupSummary(g.Key.Code, g.Key.Name,
                g.Where(c=>c.Action!="leave").Sum(c=>c.Count),g.Where(c=>c.Action=="leave").Sum(c=>c.Count))).ToArray();
}

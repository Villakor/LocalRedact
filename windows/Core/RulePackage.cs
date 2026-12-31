using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LocalRedact;

// Only metadata may be supplied. Detection expressions, protection and actions stay in the application.
internal sealed record PolicyOverlay(string Version, RequirementDefinition[] Requirements, MethodDefinition[] Methods,
    Dictionary<string,string[]> Categories, Dictionary<string,string[]> FieldHints)
{
    internal CatalogDocument Apply(CatalogDocument catalog)
    {
        static void Require(bool ok) { if (!ok) throw new InvalidDataException(); }
        // Version 1 packages created before medical fields have no binding for this detector.
        bool legacy = !Categories.ContainsKey("medical.health");
        Require(Version.Length is > 0 and <= 64 && Requirements.Length is > 0 and <= 1000 &&
            Methods.Length <= 64 && Categories.Count + (legacy ? 1 : 0) == catalog.Categories.Length && FieldHints.Count == catalog.FieldHints.Length);
        var rows = Requirements.ToDictionary(r => r.Id);
        foreach (var r in Requirements)
            Require(!string.IsNullOrWhiteSpace(r.Id) && r.SourceRow > 0 && !string.IsNullOrWhiteSpace(r.Name)
                && r.Section != null && r.Note != null && r.Confidentiality.All(x=>x!=null) && r.AllowedActions.All(x=>x!=null)
                && r.Obligation is "required" or "optional" or "unspecified" && r.Coverage is "rule" or "partial" or "manual");
        foreach (var method in Methods)
            Require(method.Id != null && method.Source != null && method.Name != null && method.Note != null && method.Coverage != null);
        var baseline = catalog.Requirements.ToDictionary(r => r.Id);
        string[] Bind(string[] references, string[] previous)
        {
            Require(references.Length <= 64 && references.All(rows.ContainsKey));
            if (previous.Any(id => baseline[id].Obligation == "required"))
                Require(references.Any(id => rows[id].Obligation == "required"));
            return references;
        }
        return catalog with {
            Version = Version, Source = "Локальный пакет", Requirements = Requirements, Methods = Methods,
            Categories = catalog.Categories.Select(c=>c with { Requirements = legacy && c.Id == "medical.health" ? [] : Bind(Categories[c.Id], c.Requirements) }).ToArray(),
            FieldHints = catalog.FieldHints.Select(h=>h with { Requirements = Bind(FieldHints[h.CategoryId], h.Requirements) }).ToArray()
        };
    }
}

public static class RulePackage
{
    private sealed record Payload(int SchemaVersion, OrganizationEntry[] Organizations, PolicyOverlay? WindowsPolicy);
    private sealed record Loaded(Payload Data, string Hash);
    private static readonly Lazy<Loaded> Active = new(Load);
    private static string FileName => Path.Combine(AppStorage.Root, "organization.json");
    internal static OrganizationEntry[] Entries => Active.Value.Data.Organizations;
    internal static string Stamp => Active.Value.Hash;
    internal static CatalogDocument Apply(CatalogDocument catalog) => Active.Value.Data.WindowsPolicy?.Apply(catalog) ?? catalog;
    public static string Status => Stamp == "base" ? "Без пакета" :
        $"Организаций в пакете — {Entries.Length}" + (Active.Value.Data.WindowsPolicy == null ? "" : " · локальный каталог");
    private static Loaded Load()
    {
        try { return Decode(Read(FileName)); }
        catch (FileNotFoundException) { return new(new(1, [], null), "base"); }
        catch (DirectoryNotFoundException) { return new(new(1, [], null), "base"); }
    }
    private static byte[] Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > 1048576) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
    private static Loaded Decode(byte[] bytes)
    {
        var data = JsonSerializer.Deserialize<Payload>(bytes, new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false, MaxDepth = 16
        }) ?? throw new InvalidDataException();
        if (data.SchemaVersion != 1 || data.Organizations.Length is < 1 or > 500) throw new InvalidDataException();
        var keys = new HashSet<string>();
        var aliases = new Dictionary<string,string>();
        int count = 0, length = 0;
        foreach (var entry in data.Organizations)
        {
            if (!Regex.IsMatch(entry.Key, @"\A[a-z0-9][a-z0-9_-]{0,63}\z") || !keys.Add(entry.Key) ||
                entry.Names.Length + entry.Qualified.Length == 0) throw new InvalidDataException();
            foreach (var name in entry.Names.Concat(entry.Qualified))
            {
                if (name.Length is < 1 or > 160 || name.Any(char.IsControl) || ++count > 1500 ||
                    (length += name.Length) > 40000) throw new InvalidDataException();
                string id = OrganizationDictionary.Normalize(name);
                if (id.Length == 0 || (!aliases.TryAdd(id,entry.Key) && aliases[id] != entry.Key)) throw new InvalidDataException();
            }
        }
        return new(data, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }
    public static void Install(string path)
    {
        var bytes = Read(path);
        var package = Decode(bytes);
        package.Data.WindowsPolicy?.Apply(PolicyCatalog.Baseline);
        _ = OrganizationDictionary.Build(package.Data.Organizations);
        Directory.CreateDirectory(AppStorage.Root);
        string temp = FileName + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(temp, bytes); File.Move(temp, FileName, true); }
        finally { File.Delete(temp); }
    }
    public static void Remove() { if (Directory.Exists(AppStorage.Root)) File.Delete(FileName); }
}

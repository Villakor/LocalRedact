using System.Text.RegularExpressions;

namespace LocalRedact;

internal static class NameForms
{
    private static string Normalize(string text) => text.ToLowerInvariant().Replace('ё', 'е');
    private static readonly Dictionary<string, HashSet<string>> Given = Build();
    private static Dictionary<string, HashSet<string>> Build()
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Add(string name, IEnumerable<string> forms)
        {
            foreach (string form in forms)
            {
                string key = Normalize(form);
                if (!result.TryGetValue(key, out var values)) result[key] = values = [];
                values.Add(Normalize(name));
            }
        }
        foreach (string name in CuratedData.GivenBases.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var forms = new List<string> { name };
            string[] endings = [];
            int remove = 0;
            if (name.EndsWith("ия")) { remove = 1; endings = ["и", "ю", "ей"]; }
            else if (name.EndsWith("ья")) { remove = 2; endings = ["ьи", "ье", "ью", "ьей", "ьею"]; }
            else if (name.EndsWith('а')) { remove = 1; endings = ["гкхжчшщ".Contains(name[^2]) ? "и" : "ы", "е", "у", "ой", "ою"]; }
            else if (name.EndsWith('я')) { remove = 1; endings = ["и", "е", "ю", "ей", "ею"]; }
            else if (name.EndsWith('й') || name.EndsWith('ь')) { remove = 1; endings = ["я", "ю", "ем", "е", "и"]; }
            else if ("бвгджзклмнпрстфхцчшщ".Contains(name[^1])) endings = ["а", "у", "ом", "е"];
            forms.AddRange(endings.Select(e => name[..(name.Length - remove)] + e));
            Add(name, forms);
        }
        Add("павел", ["павла", "павлу", "павлом", "павле"]);
        Add("петр", ["петра", "петру", "петром", "петре"]);
        Add("лев", ["льва", "льву", "львом", "льве"]);
        Add("любовь", ["любови", "любовью"]);
        return result;
    }
    internal static string? GivenKey(string value) => Given.TryGetValue(Normalize(value), out var names) && names.Count == 1 ? names.First() : null;
    internal static bool IsGiven(string value) => Given.ContainsKey(Normalize(value));
    internal static string SurnameKey(string value)
    {
        string text = Normalize(value).Replace('‑', '-');
        if (text.Contains('-')) return string.Join('-', text.Split('-').Select(SurnameKey));
        foreach (var (ending, replacement) in CuratedData.SurnameEndings)
            if (text.EndsWith(ending, StringComparison.Ordinal)) return text[..^ending.Length] + replacement;
        return text;
    }
    internal static string PatronymicKey(string value)
    {
        string text = Normalize(value);
        foreach (var ending in new[] { "ича", "ичу", "ичем", "иче" })
            if (text.EndsWith(ending, StringComparison.Ordinal)) return text[..^ending.Length] + "ич";
        foreach (var ending in new[] { "овной", "овны", "овне", "овну" })
            if (text.EndsWith(ending, StringComparison.Ordinal)) return text[..^ending.Length] + "овна";
        foreach (var ending in new[] { "евной", "евны", "евне", "евну" })
            if (text.EndsWith(ending, StringComparison.Ordinal)) return text[..^ending.Length] + "евна";
        return text;
    }
}

internal sealed record PersonIdentity(string Surname, string Given, string? Patronymic, bool Initials)
{
    internal string Key => string.Join('|', Surname, Given, Patronymic ?? "");
    private static readonly Regex Initial = Redactor.Pattern(@"[а-яё]\.");
    internal static PersonIdentity? Parse(string value)
    {
        string text = value.ToLowerInvariant();
        if (text.Contains('.'))
        {
            string surname = Initial.Replace(text, "").Trim();
            var initials = Initial.Matches(text);
            if (surname.Length == 0 || initials.Count == 0) return null;
            return new(NameForms.SurnameKey(surname), initials[0].Value[..1], initials.Count > 1 ? initials[1].Value[..1] : null, true);
        }
        string[] parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 3) return null;
        if (NameForms.GivenKey(parts[0]) is { } first)
        {
            if (parts.Length == 3 && Redactor.Pattern(@"(?:ич|вна|ична)").IsMatch(parts[1]))
                return new(NameForms.SurnameKey(parts[2]), first, NameForms.PatronymicKey(parts[1]), false);
            if (parts.Length == 2) return new(NameForms.SurnameKey(parts[1]), first, null, false);
        }
        if (NameForms.GivenKey(parts[1]) is { } second)
            return new(NameForms.SurnameKey(parts[0]), second, parts.Length == 3 ? NameForms.PatronymicKey(parts[2]) : null, false);
        return null;
    }
    internal bool Compatible(PersonIdentity other) => Surname == other.Surname &&
        (Initials ? other.Given.StartsWith(Given, StringComparison.Ordinal) : Given == other.Given) &&
        (Patronymic is null || (Initials ? other.Patronymic?.StartsWith(Patronymic, StringComparison.Ordinal) == true : Patronymic == other.Patronymic));
}

public sealed record EntityMatch(string? Key = null, string? Note = null);
public sealed class EntityContext
{
    private readonly Dictionary<string, HashSet<PersonIdentity>> people = new(StringComparer.Ordinal);
    public EntityContext(IEnumerable<string>? values = null)
    {
        foreach (var value in values ?? [])
            if (PersonIdentity.Parse(value) is { Initials: false } person)
            {
                if (!people.TryGetValue(person.Surname, out var candidates)) people[person.Surname] = candidates = [];
                candidates.Add(person);
            }
        foreach (var (surname, candidates) in people.ToArray())
            people[surname] = candidates.Where(p => p.Patronymic is not null || !candidates.Any(other => other.Patronymic is not null && p.Compatible(other))).ToHashSet();
    }
    public static EntityContext FromTexts(IEnumerable<string> texts) => new(texts.SelectMany(Names));
    internal static IEnumerable<string> Names(string text) => PersonNames.Find(text).Select(r => text.Substring(r.Start, r.Length));
    public EntityMatch Match(string value, string kind)
    {
        if (kind == "ORG") return new(OrganizationAliases.Identity(value));
        if (kind != "NAME" || PersonIdentity.Parse(value) is not { } person) return new();
        var matches = people.GetValueOrDefault(person.Surname, []).Where(person.Compatible).ToArray();
        if (matches.Length == 1) return new(matches[0].Key);
        if (matches.Length > 1) return new(null, "Неоднозначное ФИО. Подходят несколько людей в документе, упоминание получит отдельную метку.");
        return new(person.Initials ? null : person.Key);
    }
}

internal sealed class LabelSequence
{
    private readonly Dictionary<string, string> labels = new(StringComparer.Ordinal), entities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> counts = new(StringComparer.Ordinal), variants = new(StringComparer.Ordinal);
    internal string Label(string valueKey, string kind, string? entity, Func<string, bool> reserved)
    {
        if (labels.TryGetValue(valueKey, out var existing)) return existing;
        var group = entity is null ? null : kind + "|" + entity;
        string label;
        if (group is not null && entities.TryGetValue(group, out var baseLabel))
        {
            int version = variants.GetValueOrDefault(baseLabel, 1);
            do { label = baseLabel + "_V" + ++version; } while (reserved(label));
            variants[baseLabel] = version;
        }
        else
        {
            int index = counts.GetValueOrDefault(kind);
            do { label = kind + "_" + ++index; } while (reserved(label));
            counts[kind] = index;
            if (group is not null) entities[group] = label;
        }
        labels[valueKey] = label;
        return label;
    }
}

internal static class OrganizationAliases
{
    internal static string Identity(string value)
    {
        if (OrganizationDictionary.Identity(value) is { } known) return known;
        var text = Redactor.Pattern(@"[\s‑–—-]+").Replace(value.ToLowerInvariant().Replace('ё', 'е'), " ");
        var stripped = Redactor.Pattern(@"^(?:публичное акционерное общество|акционерное общество|общество с ограниченной ответственностью|пао|ао|ооо)\s*").Replace(text, "").Trim('«','»','“','”','"',' ');
        var legal = text.StartsWith("ооо") || text.StartsWith("общество с ограниченной ответственностью") ? "ooo:" :
                    text.StartsWith("пао") || text.StartsWith("публичное акционерное общество") ? "pao:" :
                    text.StartsWith("ао") || text.StartsWith("акционерное общество") ? "ao:" : "";
        return "company:" + legal + new string(stripped.Where(char.IsLetterOrDigit).ToArray());
    }
}

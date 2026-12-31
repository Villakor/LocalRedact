using System.Text.RegularExpressions;

namespace LocalRedact;

public sealed record OrganizationEntry(string Key, string[] Names, string[] Qualified);
public static class OrganizationDictionary
{
    public static IReadOnlyList<OrganizationEntry> Entries => RulePackage.Entries;
    private const string Space = @"[ \t\u00a0\u202f]";
    private const string Gap = Space + "{1,8}";
    private const string Legal = @"(?:общество с ограниченной ответственностью|публичное акционерное общество|открытое акционерное общество|закрытое акционерное общество|акционерное общество|ооо|пао|оао|зао|ао)";
    private const string Management = @"(?:(?:управляющая компания|ук)" + Gap + ")?";
    private const string OpenQuote = """[«“„\"'‘]?""";
    private const string CloseQuote = """[»”\"'’]{0,2}""";
    private const string Suffix = @"(?:" + Space + @"{0,8}\((?:ао|пао|оао|зао|акционерное общество)\))?";
    private static string Literal(string value)
    {
        if (value.StartsWith("ИЦ ", StringComparison.Ordinal)) return "ИЦ" + Gap + OpenQuote + Literal(value[3..]);
        return string.Join(@"[-‐‑–—− \t\u00a0\u202f]{1,8}",
            Regex.Split(value, @"[\s\-‐‑–—−]+").Where(s => s.Length != 0).Select(s => Regex.Escape(s).Replace(@"\.", @"\.[ \t\u00a0\u202f]{0,4}")));
    }
    private static string Alternatives(IEnumerable<string> values) => string.Join('|', values.Distinct().OrderByDescending(v => v.Length).ThenBy(v => v, StringComparer.Ordinal).Select(Literal));
    internal static Regex Expression => Cache.Expression;
    internal static Regex Build(IReadOnlyList<OrganizationEntry> entries)
    {
        if (entries.Count == 0) return Redactor.Pattern("(?!)");
        string all = Alternatives(entries.SelectMany(e => e.Names.Concat(e.Qualified)));
        string standalone = Alternatives(entries.SelectMany(e => e.Names));
        if (standalone.Length == 0) standalone = "(?!)";
        return Redactor.Pattern(@"(?i)(?<![\p{L}\p{N}_])(?:" +
            Legal + Gap + Management + OpenQuote + "(?:" + all + ")" + CloseQuote + Suffix + "|" +
            @"банк(?:а|у|ом|е)?" + Gap + OpenQuote + "(?:" + all + ")" + CloseQuote + Suffix + "|" +
            "(?:" + standalone + ")" + Suffix + @")(?![\p{L}\p{N}_])");
    }
    internal static string Normalize(string value)
    {
        var text = value.ToLowerInvariant().Replace('ё', 'е').Trim();
        text = Redactor.Pattern("^" + Legal + Gap + Management).Replace(text, "");
        text = Redactor.Pattern(@"^банк(?:а|у|ом|е)?" + Gap).Replace(text, "");
        text = Redactor.Pattern(@"\((?:ао|пао|оао|зао|акционерное общество)\)$").Replace(text, "");
        return new(text.Where(char.IsLetterOrDigit).ToArray());
    }
    private static class Cache
    {
        internal static readonly Regex Expression = Build(Entries);
        internal static readonly Dictionary<string, string> Identities = Entries.SelectMany(e => e.Names.Concat(e.Qualified).Select(n => (Name: Normalize(n), e.Key)))
            .GroupBy(v => v.Name).ToDictionary(g => g.Key, g => g.Select(v => v.Key).Distinct().Single(), StringComparer.Ordinal);
    }
    public static string? Identity(string value) => Cache.Identities.GetValueOrDefault(Normalize(value));
}

using System.Net;
using System.Text.RegularExpressions;

namespace LocalRedact;

// Context rules intentionally require an explicit key/label. General dates and short numbers are not PII on their own.
public static class SensitiveDetails
{
    private static readonly FieldRuleDefinition[] Rules = PolicyCatalog.Document.FieldRules ?? [];
    private static readonly Dictionary<string, FieldRuleDefinition> Fields = Rules.SelectMany(r => r.Aliases.Select(a => (Alias: SensitiveNumbers.NormalizeField(a), Rule: r)))
        .ToDictionary(p => p.Alias, p => p.Rule, StringComparer.Ordinal);
    private static readonly Regex Labels = Redactor.Pattern("(?i)(?<![\\p{L}\\p{N}_])(?:" + string.Join('|', Rules.Select((r, i) => "(?<r" + i + ">" + r.LabelPattern + ")")) +
        "|(?<boundary>инн|inn|снилс|snils|паспорт|passport|email|телефон|phone|фио|fullname|username|login|pan|номер\\s+карты|cardnumber))" +
        "[\\\"'»”]?[ \\t]*(?:[:=№][ \\t]*|[ \\t]+(?=[0-9]))");
    private static readonly Regex Date = Redactor.Pattern(@"\G(?:[0-9]{4}[-/.][0-9]{1,2}[-/.][0-9]{1,2}|[0-9]{1,2}[-/.][0-9]{1,2}[-/.][0-9]{2,4}|[0-9]{1,2}\s+(?:января|февраля|марта|апреля|мая|июня|июля|августа|сентября|октября|ноября|декабря)\s+[0-9]{4}|[0-9]{1,4})(?![\p{L}\p{N}_])");
    private static readonly Regex Jwt = Redactor.Pattern(@"(?<![\w.-])eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]*(?![\w.-])");
    private static readonly Regex Bearer = Redactor.Pattern(@"(?i)(?<![\w])Bearer[ \t]+[A-Za-z0-9._~+/-]{4,}={0,2}(?![\w])");
    private static readonly Regex Url = Redactor.Pattern("(?i)\\b(?:https?|ftp)://[^\\s<>\\\"'\\[\\],;]+");
    private static readonly Regex UrlKey = Redactor.Pattern(@"(?i)[?&](?:access[_-]?token|refresh[_-]?token|token|api[_-]?key|password|passwd|secret|sig|signature)=");
    private static readonly Regex Endpoint = Redactor.Pattern(@"(?<![\w.])(?<host>(?:[0-9]{1,3}\.){3}[0-9]{1,3}|\[[0-9a-fA-F:%]+\]):(?<port>[0-9]{1,5})(?![\w])");
    public static string? Kind(string? field) => field is not null && Fields.TryGetValue(SensitiveNumbers.NormalizeField(field), out var rule) ? rule.Kind : null;
    private static bool Empty(string value) => string.IsNullOrWhiteSpace(value);
    public static List<NumberFinding> Find(string input, string? field)
    {
        var found = new List<NumberFinding>();
        string? kind = Kind(field);
        if (kind is not null && !Empty(input)) found.Add(new(0, input.Length, kind, "Явное название чувствительного поля. Значение скрывается целиком, включая нестандартную запись."));
        var labels = Labels.Matches(input);
        for (int i = 0; i < labels.Count; i++)
        {
            var label = labels[i]; if (label.Groups["boundary"].Success) continue;
            int index = 0; while (index < Rules.Length && !label.Groups["r" + index].Success) index++;
            if (index == Rules.Length) continue;
            var rule = Rules[index]; int start = label.Index + label.Length;
            int end = input.Length;
            if (start >= end) continue;
            bool quoted = input[start] is '"' or '\'' or '«' or '“';
            if (quoted)
            {
                char quote = input[start] switch { '«' => '»', '“' => '”', var q => q }; start++; end = start;
                bool escape = false;
                while (end < input.Length && !Redactor.IsNewline(input[end])) { char c = input[end]; if (!escape && c == quote) break; if (!escape && c == '\\') escape = true; else escape = false; end++; }
            }
            else
            {
                string name = SensitiveNumbers.NormalizeField(label.Value);
                bool header = rule.Mode == "header" || name is "authorization" or "proxyauthorization" or "privatekey";
                if (!header && i + 1 < labels.Count) end = labels[i + 1].Index;
                for (int cursor = start; cursor < end; cursor++)
                    if (Redactor.IsNewline(input[cursor]) || !header && (input[cursor] is ';' or '|' or '\t' || rule.Mode == "atom" && (char.IsWhiteSpace(input[cursor]) || input[cursor] is ',' or '}' or ']'))) { end = cursor; break; }
                while (end > start && (char.IsWhiteSpace(input[end - 1]) || input[end - 1] is ',' or ';' or '|')) end--;
                if (rule.Mode == "date") { var date = Date.Match(input, start); if (!date.Success || date.Index != start) continue; end = Math.Min(end, start + date.Length); }
            }
            if (end > start && !Empty(input[start..end])) found.Add(new(start, end - start, rule.Kind, "Явная подпись: " + PolicyCatalog.Classify(rule.Kind).Name + ". Не является проверкой подлинности реквизита."));
        }
        foreach (Match match in Jwt.Matches(input)) found.Add(new(match.Index, match.Length, "TOKEN", "Структура JWT-подобного токена. Подпись токена не проверяется."));
        foreach (Match match in Bearer.Matches(input)) found.Add(new(match.Index, match.Length, "TOKEN", "Явная схема Bearer с токеном."));
        foreach (Match match in Url.Matches(input))
            if (Uri.TryCreate(match.Value, UriKind.Absolute, out var uri) && (uri.UserInfo.Length > 0 || UrlKey.IsMatch(match.Value)))
                found.Add(new(match.Index, match.Length, "SECRET", "URL содержит учетные данные или явно подписанный секретный параметр. Необратимая замена всего адреса."));
        foreach (Match match in Endpoint.Matches(input))
            if (IPAddress.TryParse(match.Groups["host"].Value.Trim('[', ']'), out _) && int.TryParse(match.Groups["port"].Value, out int port) && port <= 65535)
                found.Add(new(match.Groups["port"].Index, match.Groups["port"].Length, "PORT", "Порт рядом с IP-адресом. Проверен диапазон 0–65535."));
        return found;
    }
}

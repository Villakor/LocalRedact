using System.Text.RegularExpressions;

namespace LocalRedact;

public sealed record NumberFinding(int Start, int Length, string Kind, string Reason);

public static class SensitiveNumbers
{
    private const string Start = """(?<![\p{L}\p{N}_+])""";
    private const string End = """(?![\p{L}\p{N}_])""";
    private const string Gap = """[ \u00a0\u202f-]?""";
    private static readonly (string Kind, Regex Pattern)[] Patterns = [
        ("INN", Redactor.Pattern(Start + """(?:[0-9]{12}|[0-9]{10})""" + End)),
        ("SNILS", Redactor.Pattern(Start + """(?:[0-9]{3}""" + Gap + """){2}[0-9]{3}""" + Gap + """[0-9]{2}""" + End)),
        ("PASSPORT", Redactor.Pattern(Start + """(?:[0-9]{2}[ \u00a0\u202f]?[0-9]{2}[ \u00a0\u202f№:-]{1,4}(?:номер[ \u00a0\u202f№:-]{0,4})?[0-9]{6}|[0-9]{10})""" + End)),
        ("CARD", Redactor.Pattern(Start + """[2-6](?:[0-9]""" + Gap + """){11,17}[0-9]""" + End)),
        ("BANKACCOUNT", Redactor.Pattern(Start + """[0-9](?:[0-9]""" + Gap + """){18}[0-9]""" + End))
    ];
    private static readonly (string Kind, Regex Pattern)[] Labels = [
        ("INN", Redactor.Pattern("""(?i)(?<![\p{L}\p{N}_])(?:инн|inn|tax[ _-]?id)[ \t:№=«"-]{0,12}$""")),
        ("SNILS", Redactor.Pattern("""(?i)(?<![\p{L}\p{N}_])(?:снилс|snils)[ \t:№=«"-]{0,12}$""")),
        ("PASSPORT", Redactor.Pattern("""(?i)(?<![\p{L}\p{N}_])(?:паспорт(?:а|ные данные)?|passport)(?:[ \t:№=«"-]|серия|номер|рф){0,25}$""")),
        ("CARD", Redactor.Pattern("""(?i)(?<![\p{L}\p{N}_])(?:карт(?:а|ы|е|у)|номер карты|card(?:number)?|pan)[ \t:№=«"-]{0,12}$""")),
        ("BANKACCOUNT", Redactor.Pattern("""(?i)(?<![\p{L}\p{N}_])(?:[рк]\s*/\s*с|сч[её]т(?:а)?|расч[её]тный сч[её]т|корр(?:еспондентский)?[ .]*сч[её]т|bank[ _-]?account|accountnumber|iban)[ \t:№=«"-]{0,12}$"""))
    ];
    private static readonly Regex Bik = Redactor.Pattern("""(?i)(?<![\p{L}\p{N}_])бик[ \t:№=]{0,8}(04[0-9]{7})(?![0-9])""");
    public static string NormalizeField(string field) => new(field.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    public static string? Kind(string? field) => field is null ? null : NormalizeField(field) switch
    {
        "инн" or "inn" or "taxid" or "иннфизическоголица" or "иннюридическоголица" => "INN",
        "снилс" or "snils" => "SNILS",
        "паспорт" or "серияпаспорта" or "паспортныеданные" or "серияиномерпаспорта" or "номерпаспорта" or "passport" or "passportnumber" => "PASSPORT",
        "карта" or "номеркарты" or "card" or "cardnumber" or "pan" => "CARD",
        "расчетныйсчет" or "расчётныйсчёт" or "рс" or "кс" or "банковскийсчет" or "банковскийсчёт" or "корреспондентскийсчет" or "bankaccount" or "accountnumber" => "BANKACCOUNT",
        _ => null
    };
    public static int[] Digits(string value) => value.Where(c => c is >= '0' and <= '9').Select(c => c - '0').ToArray();
    public static bool ValidInn(int[] d)
    {
        if (d.Distinct().Count() <= 1) return false;
        int Sum(int[] w) => d.Zip(w).Sum(v => v.First * v.Second) % 11 % 10;
        return d.Length switch {
            10 => Sum([2,4,10,3,5,9,4,6,8]) == d[9],
            12 => Sum([7,2,4,10,3,5,9,4,6,8]) == d[10] && Sum([3,7,2,4,10,3,5,9,4,6,8]) == d[11],
            _ => false
        };
    }
    public static bool ValidSnils(int[] d)
    {
        if (d.Length != 11 || d.Distinct().Count() <= 1 || d.Take(9).Aggregate(0, (a, b) => a * 10 + b) <= 1_001_998) return false;
        int sum = d.Take(9).Select((v, i) => v * (9 - i)).Sum() % 101;
        return (sum == 100 ? 0 : sum) == d[9] * 10 + d[10];
    }
    public static bool ValidCard(int[] d) => d.Length is >= 13 and <= 19 && d.Distinct().Count() > 1 &&
        d.Reverse().Select((v, i) => i % 2 == 1 ? v * 2 : v).Sum(v => v > 9 ? v - 9 : v) % 10 == 0;
    public static bool ValidAccount(int[] account, int[] bik, bool correspondent)
    {
        if (account.Length != 20 || bik.Length != 9) return false;
        int[] prefix = correspondent ? [0, bik[4], bik[5]] : bik[^3..];
        int[] weights = [7, 1, 3];
        return prefix.Concat(account).Select((v, i) => v * weights[i % 3]).Sum() % 10 == 0;
    }
    public static string Reason(string kind, string value) => kind switch {
        "INN" => ValidInn(Digits(value)) ? "Контрольные цифры ИНН совпадают." : "Контрольные цифры ИНН не совпадают.",
        "SNILS" => ValidSnils(Digits(value)) ? "Контрольное число СНИЛС совпадает." : "Контрольное число СНИЛС не подтверждено.",
        "CARD" => ValidCard(Digits(value)) ? "Проверка Луна пройдена." : "Проверка Луна не пройдена.",
        "PASSPORT" => "Серия и номер паспорта РФ. Проверка по формату.",
        _ => "Подпись банковского счёта. Для проверки ключа нужен БИК."
    };
    public static List<NumberFinding> Find(string input, string? field)
    {
        var result = new List<NumberFinding>();
        var fieldKind = Kind(field);
        if (fieldKind is not null && !string.IsNullOrWhiteSpace(input))
            result.Add(new(0, input.Length, fieldKind, $"Чувствительное поле «{field}». " + Reason(fieldKind, input)));
        foreach (var (kind, pattern) in Patterns)
        foreach (Match match in pattern.Matches(input))
        {
            var before = input[Math.Max(0, match.Index - 100)..match.Index];
            var contextKind = Labels.FirstOrDefault(v => v.Pattern.IsMatch(before)).Kind;
            bool labeled = contextKind == kind || fieldKind == kind;
            var d = Digits(match.Value);
            bool valid = kind switch { "INN" => ValidInn(d), "SNILS" => ValidSnils(d), "CARD" => ValidCard(d), _ => false };
            if (contextKind is not null && !labeled || !labeled && !valid || kind == "PASSPORT" && d.Length != 10) continue;
            var reason = (labeled ? "Подпись или поле. " : "") + Reason(kind, match.Value);
            if (kind == "BANKACCOUNT")
            {
                int first = match.Index, last = match.Index + match.Length;
                while (first > 0 && !Redactor.IsNewline(input[first - 1])) first--;
                while (last < input.Length && !Redactor.IsNewline(input[last])) last++;
                var codes = Bik.Matches(input[first..last]);
                if (codes.Count == 1)
                    reason = ValidAccount(d, Digits(codes[0].Groups[1].Value), Redactor.Pattern(@"(?i)(?:к\s*/\s*с|корр)").IsMatch(before))
                        ? "Счёт и БИК. Контрольный ключ совпадает." : "Подпись счёта. Контрольный ключ с указанным БИК не совпадает.";
            }
            result.Add(new(match.Index, match.Length, kind, reason));
        }
        return result;
    }
}

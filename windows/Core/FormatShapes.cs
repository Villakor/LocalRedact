using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalRedact;

public sealed record ShapeResult(string? Value, string? Reason = null);
public sealed record RestoreAlias(string Value, string Type);

// Random synthetic substitutions, not an FF1/FF3 cipher. Reversibility is provided only by the encrypted local map.
internal sealed class FormatShapes
{
    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
    private readonly HashSet<string> outputs = new(StringComparer.Ordinal), originals = new(StringComparer.Ordinal);
    private const string Lower = "abcdefghijklmnopqrstuvwxyz", Upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string RussianLower = "абвгдеёжзийклмнопрстуфхцчшщъыьэюя", RussianUpper = "АБВГДЕЁЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯ";
    internal static bool IsShape(string action) => action is "shape" or "shapeFirst";
    internal static bool JsonNumber(string text) {
        try { using var d = JsonDocument.Parse(text); return d.RootElement.ValueKind == JsonValueKind.Number; } catch (JsonException) { return false; }
    }
    private static string? Alphabet(char c, bool hex) => c is >= '0' and <= '9' ? "0123456789" : hex && c is >= 'a' and <= 'f' ? "abcdef" : hex && c is >= 'A' and <= 'F' ? "ABCDEF" :
        Lower.Contains(c) ? Lower : Upper.Contains(c) ? Upper : RussianLower.Contains(c) ? RussianLower : RussianUpper.Contains(c) ? RussianUpper : null;
    internal ShapeResult Get(string input, string kind, bool first, string type = "string") {
        if (input.Length > 4096) return new(null, "Длинное значение заменено константой вместо формы: предел одного синтетического значения — 4096 символов.");
        if (type == "boolean") return new(null, "Логическое значение не допускает безопасной замены прежней длины; применена константа.");
        bool hex = kind == "MAC" || kind == "IP" && input.Contains(':');
        string key = kind + "\0" + type + "\0" + first + "\0" + input;
        if (values.TryGetValue(key, out var cached)) return new(cached);
        originals.Add(input); int mutable = 0;
        for (int i = 0; i < input.Length; i++) {
            char c = input[i]; if (type == "number" && c is 'e' or 'E') continue;
            var alphabet = Alphabet(c, hex);
            if (char.IsLetterOrDigit(c) && alphabet is null) return new(null, "Алфавит значения не поддерживается режимом формы; применена константа.");
            if (alphabet is not null && !(first && i == 0)) mutable++;
        }
        if (mutable < 4) return new(null, "Недостаточно изменяемых символов для режима формы; короткое значение заменено константой.");
        bool dateDay=kind=="DOB"&&Regex.IsMatch(input,@"^\d{2}[./-]\d{2}[./-]\d{4}$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
        bool dateYear=kind=="DOB"&&Regex.IsMatch(input,@"^\d{4}[-/]\d{2}[-/]\d{2}$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
        for (int attempt = 0; attempt < 512; attempt++) {
            var chars = input.ToCharArray();
            for (int i = 0; i < chars.Length; i++) {
                if (first && i == 0 || type == "number" && chars[i] is 'e' or 'E') continue;
                var alphabet = Alphabet(chars[i], hex); if (alphabet is null) continue;
                chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
            }
            string candidate = new(chars);
            if (kind == "IP" && input.Count(c => c == '.') == 3 && !input.Contains(':')) {
                var parts = input.Split('.'); if (parts.Any(p => !int.TryParse(p, out int n) || n > 255)) return new(null, "Некорректный формат IP; применена константа.");
                var made = new string[4];
                for (int i = 0; i < 4; i++) {
                    int low = parts[i].Length == 3 ? 100 : parts[i].Length == 2 ? 10 : 0, high = parts[i].Length == 3 ? 256 : parts[i].Length == 2 ? 100 : 10;
                    if (first && i == 0) { int power = (int)Math.Pow(10, parts[i].Length - 1); low = Math.Max(low, (parts[i][0] - '0') * power); high = Math.Min(high, (parts[i][0] - '0' + 1) * power); }
                    if (low >= high) return new(null, "Нет допустимого IP прежней формы; применена константа.");
                    made[i] = RandomNumberGenerator.GetInt32(low, high).ToString(CultureInfo.InvariantCulture);
                }
                candidate = string.Join('.', made);
            }
            if(dateDay||dateYear) {
                int year=dateYear&&first?RandomNumberGenerator.GetInt32(Math.Max(1,(input[0]-'0')*1000),Math.Min(10000,(input[0]-'0'+1)*1000)):RandomNumberGenerator.GetInt32(1900,2100);
                int month=RandomNumberGenerator.GetInt32(1,13),max=DateTime.DaysInMonth(year,month),low=1,high=max+1;
                if(dateDay&&first){low=Math.Max(1,(input[0]-'0')*10);high=Math.Min(max+1,(input[0]-'0'+1)*10);if(low>=high)continue;}
                int day=RandomNumberGenerator.GetInt32(low,high);
                candidate=dateDay?day.ToString("D2")+input[2]+month.ToString("D2")+input[5]+year.ToString("D4"):year.ToString("D4")+input[4]+month.ToString("D2")+input[7]+day.ToString("D2");
            }
            if (kind == "IP" && !IPAddress.TryParse(candidate, out _)) continue;
            if (type == "number" && !JsonNumber(candidate)) continue;
            if (kind == "DOB" && Regex.IsMatch(input, @"^\d{2}[./-]\d{2}[./-]\d{4}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)) &&
                !DateTime.TryParseExact(candidate, ["dd.MM.yyyy", "dd/MM/yyyy", "dd-MM-yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) continue;
            if (candidate == input || originals.Contains(candidate) || !outputs.Add(candidate)) continue;
            values[key] = candidate; return new(candidate);
        }
        return new(null, "Не удалось получить уникальное значение прежней формы; применена константа.");
    }
    internal static string PanMask(string input) {
        int count = input.Count(char.IsAsciiDigit), seen = 0; int visible = count is >= 13 and <= 19 ? 4 : 0; var output = new StringBuilder(input.Length);
        foreach (char c in input) { if (char.IsAsciiDigit(c)) output.Append(++seen <= count - visible ? '*' : c); else output.Append(char.IsLetterOrDigit(c) ? '*' : c); }
        return output.ToString();
    }
}

// Aho-Corasick matcher: bounded map size, a single scan per record, longest non-overlapping exact aliases.
internal sealed class AliasMatcher
{
    private sealed class Node { internal Dictionary<char,int> Next = []; internal int Fail; internal List<(string Label,string Value)> Ends = []; }
    private readonly List<Node> nodes = [new()];
    internal AliasMatcher(IReadOnlyDictionary<string, RestoreAlias> aliases) {
        foreach(var (label, alias) in aliases) { int node=0; foreach(char c in alias.Value) { if(!nodes[node].Next.TryGetValue(c,out int next)) { next=nodes.Count; nodes[node].Next[c]=next; nodes.Add(new()); } node=next; } nodes[node].Ends.Add((label,alias.Value)); }
        var queue=new Queue<int>();foreach(int n in nodes[0].Next.Values)queue.Enqueue(n);
        while(queue.Count>0) { int p=queue.Dequeue();foreach(var (c,n) in nodes[p].Next) { queue.Enqueue(n);int f=nodes[p].Fail;while(f!=0&&!nodes[f].Next.ContainsKey(c))f=nodes[f].Fail;nodes[n].Fail=nodes[f].Next.GetValueOrDefault(c); nodes[n].Ends.AddRange(nodes[nodes[n].Fail].Ends); } }
    }
    internal IEnumerable<(int Start,int Length,string Label)> Find(string text) {
        var candidates=new List<(int Start,int Length,string Label)>();int node=0;
        for(int i=0;i<text.Length;i++) { char c=text[i];while(node!=0&&!nodes[node].Next.ContainsKey(c))node=nodes[node].Fail;node=nodes[node].Next.GetValueOrDefault(c);
            foreach(var end in nodes[node].Ends) { int first=i+1-end.Value.Length,last=i+1; if(first>0&&char.IsLetterOrDigit(end.Value[0])&&char.IsLetterOrDigit(text[first-1])||last<text.Length&&char.IsLetterOrDigit(end.Value[^1])&&char.IsLetterOrDigit(text[last]))continue; candidates.Add((first,end.Value.Length,end.Label)); }
        }
        int cursor=0;foreach(var item in candidates.OrderBy(x=>x.Start).ThenByDescending(x=>x.Length)) { if(item.Start<cursor)continue;yield return item;cursor=item.Start+item.Length; }
    }
}

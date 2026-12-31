using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalRedact;

public sealed record TextInput(string Text, Encoding Encoding, byte[] Prefix)
{
    public static TextInput Decode(byte[] bytes)
    {
        int prefix = 0;
        Encoding encoding = new UTF8Encoding(false, true);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) prefix = 3;
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }))
        {
            prefix = 2;
            encoding = new UnicodeEncoding(false, false, true);
        }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }))
        {
            prefix = 2;
            encoding = new UnicodeEncoding(true, false, true);
        }
        try
        {
            var text = encoding.GetString(bytes, prefix, bytes.Length - prefix);
            if (!text.Contains('\0')) return new(text, encoding, bytes[..prefix]);
        }
        catch (DecoderFallbackException) { }
        throw new ProcessingException("Поддерживаются UTF-8 и UTF-16 с BOM.");
    }

    public byte[] Encode(string text)
    {
        var result = new byte[Prefix.Length + Encoding.GetByteCount(text)];
        Prefix.CopyTo(result, 0);
        Encoding.GetBytes(text.AsSpan(), result.AsSpan(Prefix.Length));
        return result;
    }
}

public static class TextFormats
{
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Json(string text, Redactor redactor, bool verify)
        => RewriteJson(text, redactor, verify, null);

    internal static string RestoreJson(string text, LabelRestorer restorer)
        => RewriteJson(text, null, false, restorer);

    private static string RewriteJson(string text, Redactor? redactor, bool verify, LabelRestorer? restorer)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 256 });
            using var output = new MemoryStream(bytes.Length);
            var cursor = 0;
            string? field = null; int valueIndex = 0; var fragmentStack = new Stack<string?>();
            while (reader.Read())
            {
                var start = (int)reader.TokenStartIndex;
                var end = (int)reader.BytesConsumed;
                string? replacement = null; bool rawReplacement = false;
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    field = reader.GetString();
                    if (field is not null && redactor?.HasMatch(field) == true)
                        throw new ProcessingException("В ключе JSON обнаружены конфиденциальные данные.");
                    continue;
                }
                if (reader.TokenType is JsonTokenType.EndArray or JsonTokenType.EndObject) { if (fragmentStack.Count > 0) fragmentStack.Pop(); field = null; continue; }
                string? inheritedFragment = fragmentStack.Count > 0 ? fragmentStack.Peek() : null;
                if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject) {
                    string? own = redactor is null ? null : FragmentCatalog.FieldKind(field, redactor.Fragments);
                    if (redactor is not null && Redactor.SensitiveField(field) && own is null && (inheritedFragment is null || PolicyCatalog.Classify(Redactor.FieldKind(field), field).Protection == "clear"))
                        throw new ProcessingException("В конфиденциальном поле JSON обнаружен массив или объект.");
                    if (!verify && redactor is not null && PolicyCatalog.Hint(field) is not null && own is null && inheritedFragment is null) redactor.Audit.ObserveField(redactor.CreatePlan("[объект или массив]", field));
                    fragmentStack.Push(own ?? inheritedFragment); field = null; continue;
                }
                if (redactor is not null && reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray or JsonTokenType.EndObject or JsonTokenType.EndArray))
                    redactor.Location = "JSON · значение " + (++valueIndex);
                if (reader.TokenType == JsonTokenType.String)
                {
                    var value = reader.GetString()!;
                    var clean = restorer is null ? redactor!.Transform(value, field, verify, inheritedFragment) : restorer.Text(value);
                    if (restorer is null && redactor!.TryShape(clean, out var rendered)) clean = rendered.Value;
                    if (clean != value) { replacement = clean; rawReplacement = restorer?.OriginalType(value) == "number" && FormatShapes.JsonNumber(clean); }
                }
                else if ((redactor is not null || restorer is not null) && (reader.TokenType == JsonTokenType.Number ||
                         (reader.TokenType is JsonTokenType.True or JsonTokenType.False)))
                {
                    var value = Encoding.UTF8.GetString(bytes, start, end - start);
                    string clean;
                    if (restorer is not null) { clean = restorer.Text(value); rawReplacement = clean != value && restorer.OriginalType(value) == "number" && FormatShapes.JsonNumber(clean); }
                    else {
                        redactor!.ValueType = reader.TokenType == JsonTokenType.Number ? "number" : "boolean";
                        try { clean = redactor.Transform(value, field, verify, inheritedFragment); } finally { redactor.ValueType = "string"; }
                        if (redactor.TryShape(clean, out var alias) && alias.Type == "number" && FormatShapes.JsonNumber(alias.Value)) { clean = alias.Value; rawReplacement = true; }
                    }
                    if (clean != value) replacement = clean;
                }
                field = null;
                if (replacement is not null)
                {
                    output.Write(bytes.AsSpan(cursor, start - cursor));
                    output.Write(rawReplacement ? Encoding.UTF8.GetBytes(replacement) : JsonSerializer.SerializeToUtf8Bytes(replacement, JsonOptions));
                    cursor = end;
                }
            }
            if (reader.BytesConsumed == 0) throw new JsonException();
            if (cursor == 0) return text;
            output.Write(bytes.AsSpan(cursor));
            return Encoding.UTF8.GetString(output.ToArray());
        }
        catch (JsonException) { throw new ProcessingException("Некорректный JSON."); }
    }

    private static readonly Dictionary<char, Regex> CsvPatterns = new[] { ',', ';', '\t' }.ToDictionary(
        c => c, c =>
        {
            var s = Regex.Escape(c.ToString());
            return Redactor.Pattern("\\G(\"(?:[^\"\\r\\n]|\\r|\\n|\"\")*\"|[^\"\\r\\n" + s + "]*)(\\r\\n|[\\r\\n" + s + "]|\\z)");
        });

    public static void CsvFields(string input, char delimiter, Action<int, int, string, string, string> visit)
    {
        if (delimiter is not (',' or ';' or '\t')) throw new ProcessingException("Неверный разделитель CSV.");
        int position = 0, row = 0, column = 0;
        var trailing = false;
        while (position < input.Length || trailing)
        {
            int start = position;
            if (position < input.Length && input[position] == '"')
            {
                position++;
                bool closed = false;
                while (position < input.Length)
                {
                    if (input[position++] != '"') continue;
                    if (position < input.Length && input[position] == '"') { position++; continue; }
                    closed = true; break;
                }
                if (!closed) throw new ProcessingException("В CSV не закрыты кавычки.");
            }
            else while (position < input.Length && input[position] != delimiter && input[position] is not ('\r' or '\n'))
            {
                if (input[position++] == '"') throw new ProcessingException("Некорректное экранирование CSV.");
            }
            var raw = input[start..position];
            int suffixStart = position;
            if (position < input.Length)
            {
                char next = input[position++];
                if (next != delimiter && next is not ('\r' or '\n')) throw new ProcessingException("Некорректное экранирование CSV или неверный разделитель.");
                if (next == '\r' && position < input.Length && input[position] == '\n') position++;
            }
            var suffix = input[suffixStart..position];
            var value = raw.StartsWith('"') ? raw[1..^1].Replace("\"\"", "\"") : raw;
            visit(row, column, raw, value, suffix);
            trailing = suffix.Length == 1 && suffix[0] == delimiter;
            if (trailing) column++;
            else { row++; column = 0; }
        }
    }

    public static string Csv(string input, char delimiter, bool header, Redactor redactor, bool verify)
    {
        var output = new StringBuilder(input.Length);
        var headings = new List<string>();
        CsvFields(input, delimiter, (row, column, raw, value, suffix) =>
        {
            var clean = value;
            redactor.Location = $"CSV · запись {row + 1}, столбец {column + 1}";
            if (row == 0 && header)
            {
                headings.Add(value);
                if (redactor.HasMatch(value))
                    throw new ProcessingException("В заголовке CSV обнаружены конфиденциальные данные.");
            }
            else clean = redactor.Transform(value, column < headings.Count ? headings[column] : null, verify);
            WriteCsvField(output, delimiter, raw, value, clean);
            output.Append(suffix);
        });
        return output.ToString();
    }

    internal static string RestoreCsv(string input, char delimiter, LabelRestorer restorer)
    {
        var output = new StringBuilder(input.Length);
        CsvFields(input, delimiter, (_, _, raw, value, suffix) =>
        {
            WriteCsvField(output, delimiter, raw, value, restorer.Text(value));
            output.Append(suffix);
        });
        return output.ToString();
    }

    internal static void WriteCsvField(StringBuilder output, char delimiter, string raw, string value, string clean)
    {
        if (clean == value) output.Append(raw);
        else if (raw.StartsWith('"') || clean.Contains(delimiter) || clean.Contains('"') || clean.Any(Redactor.IsNewline))
            output.Append('"').Append(clean.Replace("\"", "\"\"")).Append('"');
        else output.Append(clean);
    }

    public static byte[] ReadLimited(string path, int limit = Redactor.MaxInputBytes)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > limit) throw new ProcessingException("Размер входного файла превышает 16 МиБ.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new ProcessingException("Входной файл изменился во время чтения.");
        return bytes;
    }

    public sealed class DictionaryColumn
    {
        public string Heading { get; set; } = "";
        public List<string> Values { get; } = [];
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        public bool Invalid { get; private set; }

        public void Add(string raw)
        {
            var value = raw.Trim();
            if (value.Length == 0 || Values.Count > Redactor.DictionaryLimit || Invalid) return;
            if (raw.Any(Redactor.IsNewline) || Encoding.UTF8.GetByteCount(value) > 512) { Invalid = true; return; }
            if (seen.Add(value)) Values.Add(value);
        }

        public string[] Validate()
        {
            if (Invalid) throw new ProcessingException("В словаре есть многострочное значение или значение длиннее 512 байт.");
            Redactor.ValidateDictionary(Values);
            return Values.ToArray();
        }
    }

    public static DictionaryColumn[] DictionaryColumns(string text, char delimiter, bool header)
    {
        var columns = new List<DictionaryColumn>();
        CsvFields(text, delimiter, (row, col, _, value, _) =>
        {
            if (col >= 512) throw new ProcessingException("В CSV словаря поддерживается до 512 столбцов.");
            if (col == columns.Count) columns.Add(new DictionaryColumn());
            if (header && row == 0) columns[col].Heading = value.Length <= 80 ? value : value[..80];
            else columns[col].Add(value);
        });
        return columns.ToArray();
    }

    public static (string Text, int Added) MergeDictionary(string current, IEnumerable<string> incoming)
    {
        var seen = Redactor.DictionaryLines(current).ToHashSet(StringComparer.Ordinal);
        var added = new List<string>();
        foreach (var item in incoming)
        {
            var value = item.Trim();
            if (value.Length == 0 || !seen.Add(value)) continue;
            if (seen.Count > Redactor.DictionaryLimit)
                throw new ProcessingException("Словарь поддерживает до 500 значений.");
            added.Add(value);
        }
        Redactor.ValidateDictionary(seen);
        if (added.Count == 0) return (current, 0);
        var separator = current.Length == 0 || Redactor.IsNewline(current[^1]) ? "" : Environment.NewLine;
        return (current + separator + string.Join(Environment.NewLine, added), added.Count);
    }
}

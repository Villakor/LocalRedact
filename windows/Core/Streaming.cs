using System.Security.Cryptography;
using System.Text;

namespace LocalRedact;

internal sealed record StreamFormat(Encoding Encoding, byte[] Prefix, int Width, bool LittleEndian)
{
    internal static StreamFormat Detect(byte[] bytes, int count)
    {
        var span = bytes.AsSpan(0, count);
        if (span.StartsWith(new byte[] { 0xff, 0xfe })) return new(new UnicodeEncoding(false, false, true), [0xff, 0xfe], 2, true);
        if (span.StartsWith(new byte[] { 0xfe, 0xff })) return new(new UnicodeEncoding(true, false, true), [0xfe, 0xff], 2, false);
        return new(new UTF8Encoding(false, true), span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? [0xef, 0xbb, 0xbf] : [], 1, true);
    }
}
internal sealed record StreamSummary(string Fingerprint, long Bytes);

internal sealed class CsvRecordTransformer(char delimiter, bool header)
{
    private readonly List<string> headings = [];
    private bool first = true;
    internal int CurrentColumn { get; private set; }
    internal string Transform(string record, Func<string, string?, string> change)
    {
        var output = new StringBuilder(record.Length);
        TextFormats.CsvFields(record, delimiter, (_, col, raw, value, suffix) => {
            CurrentColumn = col + 1;
            if (first && header) { headings.Add(value); change(value, "__csv_header__"); output.Append(raw); }
            else TextFormats.WriteCsvField(output, delimiter, raw, value, change(value, col < headings.Count ? headings[col] : null));
            output.Append(suffix);
        });
        first = false;
        return output.ToString();
    }
}

internal static class Streaming
{
    internal static bool IsText(string extension) => extension is ".txt" or ".log" or ".csv";
    internal static StreamSummary Records(string path, bool csv, WorkControl? control, string stage,
        Action<string, StreamFormat> visit, Action<StreamFormat>? start = null)
    {
        if (System.IO.File.GetAttributes(path).HasFlag(FileAttributes.Directory)) throw new ProcessingException("Выберите обычный текстовый файл.");
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var line = new MemoryStream();
        var buffer = new byte[65536];
        StreamFormat? format = null;
        bool quoted = false, pendingCr = false;
        byte? carry = null;
        long consumed = 0, total = source.Length;
        void Emit()
        {
            string value;
            try { value = format!.Encoding.GetString(line.GetBuffer(), 0, (int)line.Length); }
            catch (DecoderFallbackException) { throw new ProcessingException("Поддерживаются UTF-8 и UTF-16 с BOM. В файле некорректная кодировка."); }
            if (value.Contains('\0')) throw new ProcessingException("В текстовом файле обнаружены нулевые символы.");
            visit(value, format!); line.SetLength(0);
        }
        while (true)
        {
            control?.Check();
            int read = source.Read(buffer);
            if (read == 0) break;
            hash.AppendData(buffer, 0, read); consumed += read;
            var bytes = buffer;
            int offset = 0;
            if (format is null) { format = StreamFormat.Detect(bytes, read); offset = format.Prefix.Length; start?.Invoke(format); }
            if (carry is { } previous)
            {
                bytes = new byte[read + 1]; bytes[0] = previous; Buffer.BlockCopy(buffer, 0, bytes, 1, read); read++; carry = null;
            }
            int usable = read - (read - offset) % format.Width;
            void AppendUnit(int i)
            {
                line.Write(bytes, i, format.Width);
                if (line.Length > Redactor.MaxInputBytes) throw new ProcessingException("Одна строка или запись CSV превышает 16 МиБ. Разделите эту запись на меньшие части.");
            }
            for (int cursor = offset; cursor < usable; cursor += format.Width)
            {
                int unit = format.Width == 1 ? bytes[cursor] : format.LittleEndian
                    ? bytes[cursor] | bytes[cursor + 1] << 8 : bytes[cursor] << 8 | bytes[cursor + 1];
                if (pendingCr)
                {
                    pendingCr = false;
                    if (unit == 10) { AppendUnit(cursor); Emit(); continue; }
                    Emit();
                }
                AppendUnit(cursor);
                if (csv && unit == 34) quoted = !quoted;
                bool unicodeEnding = false;
                if (!csv)
                {
                    if (unit is 11 or 12) unicodeEnding = true;
                    else if (format.Width == 2) unicodeEnding = unit is 0x85 or 0x2028 or 0x2029;
                    else
                    {
                        var data = line.GetBuffer(); int n = (int)line.Length;
                        unicodeEnding = unit == 0x85 && n >= 2 && data[n - 2] == 0xc2 ||
                            unit is 0xa8 or 0xa9 && n >= 3 && data[n - 3] == 0xe2 && data[n - 2] == 0x80;
                    }
                }
                if (!quoted && unit == 13) pendingCr = true;
                else if (!quoted && (unit == 10 || unicodeEnding)) Emit();
            }
            if (usable < read) carry = bytes[usable];
            control?.Report(stage, consumed, total);
        }
        if (format is null) { format = StreamFormat.Detect([], 0); start?.Invoke(format); }
        if (carry is not null) throw new ProcessingException("Файл заканчивается неполным символом UTF-16.");
        if (quoted) throw new ProcessingException("В CSV не закрыты кавычки.");
        if (line.Length != 0) Emit();
        control?.Report(stage, consumed, total, true);
        return new(Convert.ToHexStringLower(hash.GetHashAndReset()), consumed);
    }
    internal static string Redact(string source, string output, Redactor redactor, BatchOptions options,
                                  FileReviewDecision? decision, WorkControl? control)
    {
        Review.ValidateDecision(decision, options.ProfileId, options.Fragments);
        bool csv = Path.GetExtension(source).Equals(".csv", StringComparison.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var before = Records(source, csv, control, "Чтение контекста · " + Path.GetFileName(source), (value, _) => {
            foreach (var name in EntityContext.Names(value)) names.Add(name);
        });
        if (decision is not null && decision.Fingerprint != before.Fingerprint)
            throw new ProcessingException("Файл изменился после просмотра. Выполните просмотр повторно.");
        redactor.Context = new(names);
        string temporary = output + ".tmp";
        try
        {
            using var writer = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
            var parser = new CsvRecordTransformer(options.Delimiter, options.Header);
            using var fragmentScope = csv ? null : redactor.BeginFragmentScope();
            long recordNumber = 0;
            var after = Records(source, csv, control, "Обезличивание · " + Path.GetFileName(source), (value, format) => {
                string cleaned; recordNumber++;
                redactor.Location = "Строка " + recordNumber;
                if (csv) cleaned = parser.Transform(value, (text, field) => {
                    redactor.Location = $"CSV · запись {recordNumber}, столбец {parser.CurrentColumn}";
                    if (field == "__csv_header__") { redactor.Transform(text, verify: true); return text; }
                    var result = redactor.Transform(text, field); redactor.Transform(result, field, true); return result;
                });
                else { cleaned = redactor.Plain(value); redactor.Plain(cleaned, true); }
                writer.Write(format.Encoding.GetBytes(redactor.Display(cleaned)));
            }, format => writer.Write(format.Prefix));
            if (before.Fingerprint != after.Fingerprint) throw new ProcessingException("Исходный файл изменился во время обработки. Повторите запуск.");
            control?.Check(); writer.Flush(true); writer.Dispose();
            System.IO.File.Move(temporary, output);
            return before.Fingerprint;
        }
        finally { RestoreStore.DeleteFile(temporary); }
    }
    internal static RestoreResult Restore(string source, string destination, char delimiter, LabelRestorer restorer,
                                         string? expectedFingerprint, WorkControl? control)
    {
        string final = Path.Combine(destination, "LocalRedact-Restored-" + Guid.NewGuid().ToString("N"));
        string staging = WorkFiles.Staging(final);
        string name = "restored" + Path.GetExtension(source).ToLowerInvariant();
        try
        {
            using var writer = new FileStream(Path.Combine(staging, name), FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
            bool csv = Path.GetExtension(source).Equals(".csv", StringComparison.OrdinalIgnoreCase);
            var parser = new CsvRecordTransformer(delimiter, false);
            var summary = Records(source, csv, control, "Восстановление · " + Path.GetFileName(source), (value, format) => {
                restorer.BeginRecord();
                string restored = csv ? parser.Transform(value, (text, _) => restorer.Text(text)) : restorer.Text(value);
                writer.Write(format.Encoding.GetBytes(restored));
            }, format => writer.Write(format.Prefix));
            if (expectedFingerprint is not null && summary.Fingerprint != expectedFingerprint)
                throw new ProcessingException("Файл изменился после проверки меток. Выполните проверку повторно.");
            if (restorer.Replaced == 0) throw new ProcessingException("Восстанавливаемые метки не найдены.");
            control?.Check(); writer.Flush(true); writer.Dispose();
            System.IO.File.WriteAllText(Path.Combine(staging, "restore-report.txt"), $"Восстановлено вхождений: {restorer.Replaced}\nНеизвестных меток: {restorer.Unknown}\nНевыбранные и изменённые значения не угадываются.\n", new UTF8Encoding(true));
            control?.Check(); WorkFiles.Publish(staging, final);
            return new(Path.Combine(final, name), restorer.Replaced, restorer.Unknown);
        }
        finally { RestoreStore.DeleteDirectory(staging); }
    }
}

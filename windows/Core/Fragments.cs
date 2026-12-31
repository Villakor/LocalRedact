using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalRedact;

public sealed record BlockRule(string Id, string Name, string Start, string End, string Kind, bool Enabled = true);
public sealed record FragmentField(string Name, string Kind);
public sealed record ParagraphRule(string Prefix, string Kind);
public sealed record FragmentTemplate(string Id, string Name, string Description, BlockRule[] Blocks, FragmentField[] Fields, ParagraphRule[] Paragraphs);
internal sealed record TemplateDocument(int SchemaVersion, string Version, BlockRule[] Common, FragmentTemplate[] Templates);
public sealed record FragmentSettings(string TemplateId = "general", BlockRule[]? CustomRules = null);
public sealed record FragmentTag(string RuleId, string Name, bool Start, long Number);
internal sealed record FragmentRegion(int Start, int Length, string Kind, FragmentTag Tag);
internal sealed record FragmentState(BlockRule? Active = null, int Depth = 0, long Number = 0);
internal sealed record FragmentScan(long Version, FragmentState Next, FragmentRegion[] Regions, string[] Issues);

public static class FragmentCatalog
{
    private static readonly byte[] Bytes = Read();
    private static readonly TemplateDocument Data = JsonSerializer.Deserialize<TemplateDocument>(Bytes, PolicyCatalog.JsonOptions) ?? throw new ProcessingException("Шаблоны недоступны.");
    public static IReadOnlyList<FragmentTemplate> Templates => Data.Templates;
    public static string Hash { get; } = Convert.ToHexStringLower(SHA256.HashData(Bytes));
    private static byte[] Read() { using var s = typeof(FragmentCatalog).Assembly.GetManifestResourceStream("LocalRedact.Policy.templates.json") ?? throw new ProcessingException("Встроенные шаблоны недоступны."); using var o = new MemoryStream(); s.CopyTo(o); return o.ToArray(); }
    static FragmentCatalog() {
        if (Data.SchemaVersion != 1 || Data.Templates.Select(t => t.Id).Distinct().Count() != Data.Templates.Length) throw new ProcessingException("Некорректный набор шаблонов.");
        foreach (var t in Templates) { foreach (var r in t.Blocks.Concat(Data.Common)) Validate(r, false); foreach (var k in t.Fields.Select(f => f.Kind).Concat(t.Paragraphs.Select(p => p.Kind))) ValidateKind(k); }
    }
    public static FragmentTemplate Get(string id = "general") => Templates.FirstOrDefault(t => t.Id == id) ?? throw new ProcessingException("Неизвестный шаблон обработки.");
    private static void ValidateKind(string kind) { if (!PolicyCatalog.Document.Categories.Any(c => c.Kinds.Contains(kind) && c.Protection == "irreversible")) throw new ProcessingException("Неизвестная категория конфиденциального блока."); }
    public static void Validate(BlockRule r, bool custom = true) {
        if (r is null || string.IsNullOrWhiteSpace(r.Id) || r.Id.Length > 40 || r.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') ||
            string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 80 || r.Name.Any(Redactor.IsNewline) ||
            string.IsNullOrWhiteSpace(r.Start) || string.IsNullOrWhiteSpace(r.End) || r.Start.Length > 256 || r.End.Length > 256 ||
            r.Start.Any(Redactor.IsNewline) || r.End.Any(Redactor.IsNewline) || r.Start != r.Start.Trim() || r.End != r.End.Trim() ||
            string.Equals(r.Start, r.End, StringComparison.OrdinalIgnoreCase)) throw new ProcessingException("Укажите разные начальную и конечную строки до 256 символов без переводов строк. Название — до 80 символов.");
        ValidateKind(r.Kind);
        if (custom && r.Id.StartsWith("builtin", StringComparison.Ordinal)) throw new ProcessingException("Некорректный идентификатор пользовательского правила.");
    }
    public static FragmentSettings Snapshot(FragmentSettings? settings = null) {
        settings ??= new(); _ = Get(settings.TemplateId); var rules = (settings.CustomRules ?? []).Select(r => r is null ? throw new ProcessingException("Некорректное правило блока.") : r with { }).ToArray();
        if (rules.Length > 32 || rules.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != rules.Length) throw new ProcessingException("Поддерживается до 32 пользовательских правил с разными идентификаторами.");
        foreach (var r in rules) Validate(r);
        var all = Data.Common.Concat(Get(settings.TemplateId).Blocks).Concat(rules.Where(r => r.Enabled)).ToArray();
        if (all.Any(a => all.Any(b => string.Equals(a.Start, b.End, StringComparison.OrdinalIgnoreCase))) || all.Select(r => r.Start).Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Length) throw new ProcessingException("Начальные строки включённых блоков должны различаться.");
        return new(settings.TemplateId, rules);
    }
    public static bool IsDefault(FragmentSettings? settings) => (settings?.TemplateId ?? "general") == "general" && !(settings?.CustomRules?.Any(r => r.Enabled) ?? false);
    public static string Stamp(FragmentSettings? settings = null) { var s = Snapshot(settings); return Data.Version + ":" + Hash + ":" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(s, PolicyCatalog.JsonOptions))); }
    internal static BlockRule[] Rules(FragmentSettings settings) => Data.Common.Concat(Get(settings.TemplateId).Blocks).Select(r => r with { Id = "builtin-" + r.Id }).Concat((settings.CustomRules ?? []).Where(r => r.Enabled).Select((r, i) => r with { Name = "Пользовательский блок " + (i + 1), Id = "custom-" + r.Id })).ToArray();
    public static string? FieldKind(string? field, FragmentSettings settings) => field is null ? null : Get(settings.TemplateId).Fields.FirstOrDefault(f => SensitiveNumbers.NormalizeField(f.Name) == SensitiveNumbers.NormalizeField(field))?.Kind;
    public static string KeepLineBreaks(string original, string replacement) => replacement + new string(original.Where(Redactor.IsNewline).ToArray());
}

// Preview is pure. Only a committed plan advances the scope, so post-checks and previews cannot consume a block boundary.
internal sealed class FragmentSession
{
    private FragmentState state = new(); private long version;
    private readonly FragmentSettings settings; private readonly BlockRule[] rules; private readonly bool paragraph;
    internal bool Open => state.Active is not null;
    internal FragmentSession(FragmentSettings settings, bool paragraph = false) { this.settings = settings; rules = FragmentCatalog.Rules(settings); this.paragraph = paragraph; }
    internal FragmentScan Preview(string text, string? field = null, string? forcedKind = null, bool finish = false) {
        var next = state; var regions = new List<FragmentRegion>(); var issues = new HashSet<string>(StringComparer.Ordinal);
        void Add(int start, int end, string kind, FragmentTag tag) {
            if (end <= start) return;
            if (regions.Count > 0 && !tag.Start && regions[^1].Tag.Number == tag.Number && regions[^1].Tag.RuleId == tag.RuleId) {
                var old = regions[^1]; regions[^1] = old with { Length = end - old.Start }; return;
            }
            regions.Add(new(start, end - start, kind, tag));
        }
        var wholeKind = forcedKind ?? FragmentCatalog.FieldKind(field, settings);
        if (wholeKind is not null && !string.IsNullOrWhiteSpace(text)) Add(0, text.Length, wholeKind, new("field-" + wholeKind, "Поле выбранного шаблона", true, -1));
        int offset = 0;
        while (offset < text.Length) {
            int end = offset; while (end < text.Length && !Redactor.IsNewline(text[end])) end++;
            string line = text[offset..end].Trim(); bool started = false;
            if (next.Active is null) {
                var begin = rules.FirstOrDefault(r => string.Equals(line, r.Start, StringComparison.OrdinalIgnoreCase));
                if (begin is not null) { next = new(begin, 1, next.Number + 1); started = true; }
                else if (rules.Any(r => string.Equals(line, r.End, StringComparison.OrdinalIgnoreCase))) issues.Add("Конечная строка блока найдена без начальной; предшествующий текст требует ручной проверки.");
            } else if (string.Equals(line, next.Active.Start, StringComparison.OrdinalIgnoreCase)) {
                if (next.Depth >= 64) throw new ProcessingException("Вложенность конфиденциальных блоков превышает 64.");
                next = next with { Depth = next.Depth + 1 }; issues.Add("Вложенная начальная строка того же блока: применена обработка до соответствующего закрытия.");
            }
            if (next.Active is { } active) {
                if (wholeKind is null) Add(offset, end, active.Kind, new(active.Id, active.Name, started, next.Number));
                if (!started && string.Equals(line, active.End, StringComparison.OrdinalIgnoreCase)) next = next.Depth == 1 ? new(null, 0, next.Number) : next with { Depth = next.Depth - 1 };
            } else if (wholeKind is null) {
                var p = FragmentCatalog.Get(settings.TemplateId).Paragraphs.FirstOrDefault(p => line.StartsWith(p.Prefix, StringComparison.OrdinalIgnoreCase));
                if (p is not null) {
                    int last = paragraph ? text.TrimEnd('\r','\n','\u0085','\u2028','\u2029','\v','\f').Length : end;
                    next = next with { Number = next.Number + 1 };
                    Add(offset, last, p.Kind, new("paragraph-" + p.Kind, "Абзац выбранного шаблона", true, next.Number));
                    if (paragraph) break;
                }
            }
            offset = end; if (offset < text.Length && text[offset++] == '\r' && offset < text.Length && text[offset] == '\n') offset++;
        }
        if (finish && next.Active is not null) issues.Add("Конец конфиденциального блока не найден: остаток области скрыт. Проверьте границы блока.");
        return new(version, next, regions.ToArray(), issues.ToArray());
    }
    internal void Commit(FragmentScan scan) { if (scan.Version != version) throw new ProcessingException("Состояние блока изменилось после просмотра плана. Повторите поиск."); state = scan.Next; version++; }
    internal string? Finish() => Open ? "Конец конфиденциального блока не найден: остаток области скрыт. Проверьте границы блока." : null;
}

internal sealed record BlockLibraryState(int Version, BlockRule[] Rules);
public sealed class BlockLibrary
{
    private readonly string path = Path.Combine(AppStorage.Root, "BlockRules-v1.json");
    public BlockRule[] Rules { get; private set; } = [];
    public string? Error { get; private set; }
    public BlockLibrary() {
        try { if (!File.Exists(path)) return; if (new FileInfo(path).Length > 128 * 1024) throw new ProcessingException("Большая библиотека блоков."); var state = JsonSerializer.Deserialize<BlockLibraryState>(File.ReadAllBytes(path), PolicyCatalog.JsonOptions) ?? throw new JsonException(); if (state.Version != 1 || state.Rules is null) throw new JsonException(); Rules = FragmentCatalog.Snapshot(new("general", state.Rules)).CustomRules!; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ProcessingException or ArgumentException) { Error = "Не удалось прочитать правила блоков. Повреждённый файл не будет перезаписан."; }
    }
    public void Save(IEnumerable<BlockRule> rules) {
        if (Error is not null) throw new ProcessingException(Error);
        var snapshot = FragmentCatalog.Snapshot(new("general", rules.ToArray())); var bytes = JsonSerializer.SerializeToUtf8Bytes(new BlockLibraryState(1, snapshot.CustomRules!), PolicyCatalog.JsonOptions);
        Directory.CreateDirectory(AppStorage.Root); string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { using (var s = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write)) { s.Write(bytes); s.Flush(true); } File.Move(temporary, path, true); Rules = snapshot.CustomRules!; }
        finally { RestoreStore.DeleteFile(temporary); }
    }
}

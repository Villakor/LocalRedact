using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalRedact;

public sealed record RestoreManifest(string Path, Dictionary<string, int> Counts, Dictionary<string, string> Contexts, string? Fingerprint = null);
public sealed record RestoreArchive(int Version, Dictionary<string, string> Originals, List<RestoreManifest> Files, Dictionary<string, RestoreAlias>? Aliases = null);
public sealed record RestoreSession(string Id, DateTime Date);

public static class RestoreStore
{
    private const int MaxMapBytes = 64 * 1024 * 1024, SaltSize = 16, NonceSize = 12, TagSize = 16;
    private const int Overhead = SaltSize + NonceSize + TagSize;
    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal static string DirectoryPath => Path.Combine(AppStorage.Root, "Restore-v1");
    public static void ValidatePassword(string password)
    {
        if (password.EnumerateRunes().Count() < 8 || Encoding.UTF8.GetByteCount(password) > 1024)
            throw new ProcessingException("Введите пароль восстановления от 8 символов и до 1024 байт.");
    }
    private static byte[] Key(string password, ReadOnlySpan<byte> salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32);
    private static void ValidateId(string id)
    {
        if (id.Length != 32 || id.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ProcessingException("Некорректный идентификатор карты.");
    }
    public static string Save(string id, Dictionary<string, string> values, string password, IReadOnlyList<RestoreManifest>? files = null, IReadOnlyDictionary<string, RestoreAlias>? aliases = null)
    {
        ValidateId(id); ValidatePassword(password);
        var plain = JsonSerializer.SerializeToUtf8Bytes(new RestoreArchive(aliases?.Count > 0 ? 3 : 2, values, files?.ToList() ?? [], aliases?.Count > 0 ? new(aliases) : null), JsonOptions);
        try
        {
            if (plain.Length > MaxMapBytes) throw new ProcessingException("Карта восстановления превышает 64 МиБ. Обработайте меньше файлов за один раз.");
            var sealedBytes = new byte[plain.Length + Overhead];
            var salt = sealedBytes.AsSpan(0, SaltSize);
            var nonce = sealedBytes.AsSpan(SaltSize, NonceSize);
            RandomNumberGenerator.Fill(salt); RandomNumberGenerator.Fill(nonce);
            var key = Key(password, salt);
            try
            {
                using var aes = new AesGcm(key, TagSize);
                aes.Encrypt(nonce, plain, sealedBytes.AsSpan(SaltSize + NonceSize, plain.Length),
                            sealedBytes.AsSpan(sealedBytes.Length - TagSize), Encoding.ASCII.GetBytes(id));
            }
            finally { CryptographicOperations.ZeroMemory(key); }
            Directory.CreateDirectory(DirectoryPath);
            var target = Path.Combine(DirectoryPath, id + ".map");
            var staging = target + ".tmp";
            try
            {
                using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write))
                { stream.Write(sealedBytes); stream.Flush(true); }
                System.IO.File.Move(staging, target);
                return target;
            }
            finally { DeleteFile(staging); }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public static Dictionary<string, string> Load(string id, string password) => LoadArchive(id, password).Originals;
    public static RestoreArchive LoadArchive(string id, string password)
    {
        ValidateId(id); ValidatePassword(password);
        byte[] sealedBytes;
        try { sealedBytes = TextFormats.ReadLimited(Path.Combine(DirectoryPath, id + ".map"), MaxMapBytes + Overhead); }
        catch (IOException) { throw new ProcessingException("Карта для этих меток не найдена на этом компьютере или недоступна."); }
        if (sealedBytes.Length < Overhead) throw new ProcessingException("Карта восстановления повреждена.");
        var plain = new byte[sealedBytes.Length - Overhead];
        var key = Key(password, sealedBytes.AsSpan(0, SaltSize));
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(sealedBytes.AsSpan(SaltSize, NonceSize), sealedBytes.AsSpan(SaltSize + NonceSize, plain.Length),
                        sealedBytes.AsSpan(sealedBytes.Length - TagSize), plain, Encoding.ASCII.GetBytes(id));
            using var json = JsonDocument.Parse(plain);
            if (json.RootElement.TryGetProperty("version", out var version))
            {
                if (version.GetInt32() is not (2 or 3)) throw new JsonException();
                var archive = JsonSerializer.Deserialize<RestoreArchive>(plain, JsonOptions) ?? throw new JsonException();

                if (archive.Originals is null || archive.Originals.Values.Any(v => v is null) || archive.Files is null || archive.Files.Any(f => f is null || f.Path is null || f.Counts is null || f.Contexts is null)) throw new JsonException();
                if (archive.Version == 3 && (archive.Aliases is null || archive.Aliases.Count == 0 || archive.Aliases.Any(a => !archive.Originals.ContainsKey(a.Key) || a.Value is null || string.IsNullOrEmpty(a.Value.Value) || a.Value.Value.Length > 4096 || a.Value.Type is not ("string" or "number") || a.Value.Type == "number" && !FormatShapes.JsonNumber(archive.Originals[a.Key])) || archive.Aliases.Values.Select(a => a.Value).Distinct(StringComparer.Ordinal).Count() != archive.Aliases.Count)) throw new JsonException();
                return archive;
            }
            return new(2, JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? throw new JsonException(), []);
        }
        catch (Exception error) when (error is CryptographicException or JsonException or InvalidOperationException)
        { throw new ProcessingException("Не удалось открыть карту. Проверьте пароль восстановления. Карта также могла быть повреждена."); }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }
    public static RestoreSession[] Sessions()
    {
        if (!Directory.Exists(DirectoryPath)) return [];
        return Directory.EnumerateFiles(DirectoryPath, "*.map").Select(p => new RestoreSession(Path.GetFileNameWithoutExtension(p), System.IO.File.GetLastWriteTime(p)))
            .Where(s => s.Id.Length == 32 && s.Id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')).OrderByDescending(s => s.Date).ToArray();
    }
    internal static void DeleteFile(string path)
    { try { System.IO.File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    internal static void DeleteDirectory(string path)
    { try { Directory.Delete(path, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
}

internal sealed record RecognizedToken(int Start, int Length, string Label, string Id, bool Repaired) {
    internal string Canonical => "<" + Label + "_" + Id + ">";
}
internal sealed class LabelRestorer
{
    internal static readonly Regex Token = Redactor.Pattern(@"<([A-Z]+_[1-9][0-9]*(?:_V[1-9][0-9]*)?)_([0-9a-f]{32})>");
    private static readonly Regex Flexible = Redactor.Pattern(@"[<＜\[]\s{0,3}(?<label>[A-Za-z]{2,24}\s{0,3}_\s{0,3}[1-9][0-9]{0,8}(?:\s{0,3}_\s{0,3}[Vv]\s{0,3}[1-9][0-9]{0,8})?)\s{0,3}_\s{0,3}(?<id>[0-9a-fA-F](?:[ \t\r\n]{0,3}[0-9a-fA-F]){31})\s{0,3}[>＞\]]");
    internal static RecognizedToken[] Recognize(string input) => Flexible.Matches(input).Select(m => {
        string label = new(m.Groups["label"].Value.Where(c => !char.IsWhiteSpace(c)).ToArray());
        string id = new(m.Groups["id"].Value.Where(c => !char.IsWhiteSpace(c)).ToArray());
        label=label.ToUpperInvariant();id=id.ToLowerInvariant();var canonical="<"+label+"_"+id+">";
        return new RecognizedToken(m.Index,m.Length,label,id,input.Substring(m.Index,m.Length)!=canonical);
    }).ToArray();
    private readonly Func<string, Dictionary<string,string>> load;
    private string? batchId;private Dictionary<string,string>? originals;private int remainingCharacters=32*1024*1024;
    private readonly RestoreArchive? selected;private readonly AliasMatcher? matcher;private readonly Dictionary<string,string> selectedTypes = new(StringComparer.Ordinal);private readonly IReadOnlySet<string>? labels;
    internal int Replaced { get; private set; } internal int Unknown { get; private set; }
    internal bool InspectOnly { get; init; } internal Action<string>? Inspect { get; init; } internal WorkControl? Control { get; init; }
    internal LabelRestorer(string password):this(id=>RestoreStore.Load(id,password)){}
    internal LabelRestorer(Func<string,Dictionary<string,string>> load){this.load=load;}
    internal LabelRestorer(string password,string id,RestoreArchive archive,RestoreManifest baseline,IReadOnlySet<string> included):this(password) {
        batchId=id;selected=archive;originals=archive.Originals;labels=included;
        var aliases=(archive.Aliases??[]).Where(p=>baseline.Counts.ContainsKey(p.Key)&&included.Contains(p.Key)).ToDictionary();matcher=new(aliases);foreach(var a in aliases.Values)selectedTypes[a.Value]=a.Type;
    }
    internal string? OriginalType(string value) => selectedTypes.GetValueOrDefault(value);
    internal void BeginRecord()=>remainingCharacters=32*1024*1024;
    internal List<Redactor.Edit> Edits(string input) {
        Control?.Check();Inspect?.Invoke(input);if(InspectOnly)return [];
        var found=new List<(int Start,int Length,string Label)>();
        foreach(var token in Recognize(input)) {
            if(batchId is not null&&batchId!=token.Id)throw new ProcessingException("В файле метки из разных запусков. Разделите наборы перед восстановлением.");
            originals??=load(token.Id);batchId=token.Id;
            if(originals.ContainsKey(token.Label)) {if(labels is null||labels.Contains(token.Label))found.Add((token.Start,token.Length,token.Label));}else Unknown++;
        }
        if(matcher is not null)found.AddRange(matcher.Find(input));
        var edits=new List<Redactor.Edit>();int cursor=0;
        foreach(var f in found.OrderBy(f=>f.Start).ThenByDescending(f=>f.Length)) {
            if(f.Start<cursor)continue;string original=originals![f.Label];if(original.Length>remainingCharacters)throw new ProcessingException("Восстановленная запись превышает допустимый размер.");
            remainingCharacters-=original.Length;edits.Add(new(f.Start,f.Length,original));cursor=f.Start+f.Length;Replaced++;
        }
        return edits;
    }
    internal string Text(string input) {var edits=Edits(input);if(edits.Count==0)return input;var output=new StringBuilder(input.Length);int cursor=0;foreach(var e in edits){output.Append(input,cursor,e.Start-cursor).Append(e.Replacement);cursor=e.Start+e.Length;}return output.Append(input,cursor,input.Length-cursor).ToString();}
}

public sealed record RestoreSelection(string MapId,string Baseline,HashSet<string> Labels,bool Reviewed);

public sealed record RestoreResult(string Path, int Replaced, int Unknown);
public static class Restore
{
    public static readonly HashSet<string> Extensions = [".txt", ".log", ".csv", ".json", ".docx", ".xlsx"];
    public static RestoreResult File(string source, string destination, char delimiter, string password,
                                     string? expectedFingerprint = null, WorkControl? control = null, RestoreSelection? selection = null)
    {
        RestoreStore.ValidatePassword(password);
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (!Extensions.Contains(extension)) throw new ProcessingException("Для восстановления подходят TXT, LOG, CSV, JSON, DOCX и XLSX.");
        if (!Directory.Exists(destination)) throw new ProcessingException("Папка сохранения недоступна.");
        LabelRestorer restorer;
        if(selection is not null) {
            var archive=RestoreStore.LoadArchive(selection.MapId,password);
            var baseline=archive.Files.FirstOrDefault(f=>f.Path==selection.Baseline)??throw new ProcessingException("Выберите исходный файл из карты и повторите проверку.");
            if(!selection.Reviewed||expectedFingerprint is null||selection.Labels.Count==0||selection.Labels.Any(l=>!baseline.Counts.ContainsKey(l)||!archive.Originals.ContainsKey(l)))throw new ProcessingException("Проверьте и выберите восстанавливаемые значения.");
            restorer=new(password,selection.MapId,archive,baseline,selection.Labels){Control=control};
        } else restorer=new(password){Control=control};
        if (Streaming.IsText(extension)) return Streaming.Restore(source, destination, delimiter, restorer, expectedFingerprint, control);
        control?.Report("Чтение и восстановление документа", force: true);
        var input = TextFormats.ReadLimited(source);
        if (expectedFingerprint is not null && Review.Fingerprint(input) != expectedFingerprint)
            throw new ProcessingException("Файл изменился после проверки меток. Выполните проверку повторно.");
        byte[] result;
        if (extension is ".docx" or ".xlsx") result = Office.Restore(input, extension == ".docx", restorer);
        else { var text = TextInput.Decode(input); result = text.Encode(TextFormats.RestoreJson(text.Text, restorer)); }
        control?.Check();
        if (restorer.Replaced == 0) throw new ProcessingException("Восстанавливаемые метки не найдены. Проверьте, что файл обезличен с картой и метки сохранились целиком.");
        var final = Path.Combine(destination, "LocalRedact-Restored-" + Guid.NewGuid().ToString("N"));
        var staging = WorkFiles.Staging(final);
        try
        {
            var name = "restored" + extension;
            System.IO.File.WriteAllBytes(Path.Combine(staging, name), result);
            System.IO.File.WriteAllText(Path.Combine(staging, "restore-report.txt"), $"Восстановлено вхождений: {restorer.Replaced}\nНеизвестных меток: {restorer.Unknown}\nНевыбранные и изменённые значения не угадываются.\n", new UTF8Encoding(true));
            control?.Check(); WorkFiles.Publish(staging, final);
            return new(Path.Combine(final, name), restorer.Replaced, restorer.Unknown);
        }
        finally { RestoreStore.DeleteDirectory(staging); }
    }
}

internal static class WorkFiles
{
    internal static string Staging(string final)
    {
        string staging = Path.Combine(Path.GetDirectoryName(final)!, "." + Path.GetFileName(final));
        Directory.CreateDirectory(staging);
        if (OperatingSystem.IsWindows()) System.IO.File.SetAttributes(staging, System.IO.File.GetAttributes(staging) | FileAttributes.Hidden);
        return staging;
    }
    internal static void Publish(string staging, string final)
    {
        if (OperatingSystem.IsWindows()) System.IO.File.SetAttributes(staging, System.IO.File.GetAttributes(staging) & ~FileAttributes.Hidden);
        Directory.Move(staging, final);
    }
}

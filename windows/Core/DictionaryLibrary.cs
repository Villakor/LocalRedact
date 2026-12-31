using System.Text.Json;

namespace LocalRedact;

public sealed record SavedDictionary(string Id, string Name, string[] Values, bool Enabled);
internal sealed record DictionaryState(int Version, string Draft, List<SavedDictionary> Dictionaries);
public sealed class DictionaryLibrary
{
    private const int MaxStoreBytes = 8 * 1024 * 1024;
    private readonly string path;
    private DictionaryState state = new(1, "", []);
    public string? Error { get; private set; }
    public string Draft => state.Draft;
    public IReadOnlyList<SavedDictionary> Dictionaries => state.Dictionaries;
    public DictionaryLibrary()
    {
        path = Path.Combine(AppStorage.Root, "Dictionaries-v1.json");
        if (!File.Exists(path)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<DictionaryState>(TextFormats.ReadLimited(path, MaxStoreBytes), RestoreStore.JsonOptions);
            if (loaded is null || loaded.Version != 1 || loaded.Draft is null || loaded.Dictionaries is null || loaded.Dictionaries.Any(d => d is null) ||
                loaded.Dictionaries.Select(d => d.Id).Distinct().Count() != loaded.Dictionaries.Count) throw new JsonException();
            foreach (var d in loaded.Dictionaries) Validate(d);
            state = loaded;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ProcessingException or ArgumentException)
        { Error = "Не удалось прочитать библиотеку словарей. Файл не будет перезаписан. Проверьте " + path; }
    }
    public string[] Effective(string? draft = null)
    {
        var values = Redactor.DictionaryLines(draft ?? state.Draft)
            .Concat(state.Dictionaries.Where(d => d.Enabled).SelectMany(d => d.Values)).Distinct(StringComparer.Ordinal).ToArray();
        Redactor.ValidateDictionary(values); return values;
    }
    private static void Validate(SavedDictionary dictionary)
    {
        if (string.IsNullOrWhiteSpace(dictionary.Name) || dictionary.Name.Length > 80 || dictionary.Values is null ||
            string.IsNullOrEmpty(dictionary.Id) || dictionary.Id.Length != 32 || dictionary.Id.Any(c => !char.IsAsciiHexDigit(c)))
            throw new ProcessingException("Укажите название словаря длиной до 80 символов.");
        Redactor.ValidateDictionary(dictionary.Values);
    }
    private void Commit(DictionaryState proposed)
    {
        if (Error is not null) throw new ProcessingException(Error);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(proposed, RestoreStore.JsonOptions);
        if (bytes.Length > MaxStoreBytes) throw new ProcessingException("Библиотека словарей превышает 8 МиБ.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write)) { stream.Write(bytes); stream.Flush(true); }
            File.Move(temporary, path, true); state = proposed;
        }
        finally { RestoreStore.DeleteFile(temporary); }
    }
    public void SaveDraft(string text) => Commit(state with { Draft = text });
    public string Save(string? id, string name, IEnumerable<string> values)
    {
        var dictionary = new SavedDictionary(id ?? Guid.NewGuid().ToString("N"), name.Trim(), values.Select(v => v.Trim()).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).ToArray(),
                                             state.Dictionaries.FirstOrDefault(d => d.Id == id)?.Enabled ?? true);
        Validate(dictionary);
        var dictionaries = state.Dictionaries.Where(d => d.Id != dictionary.Id).Append(dictionary).ToList();
        var active = Redactor.DictionaryLines(state.Draft).Concat(dictionaries.Where(d => d.Enabled).SelectMany(d => d.Values)).Distinct(StringComparer.Ordinal).ToArray();
        Redactor.ValidateDictionary(active);
        Commit(state with { Dictionaries = dictionaries }); return dictionary.Id;
    }
    public void SetEnabled(string id, bool enabled)
    {
        var dictionaries = state.Dictionaries.Select(d => d.Id == id ? d with { Enabled = enabled } : d).ToList();
        var active = Redactor.DictionaryLines(state.Draft).Concat(dictionaries.Where(d => d.Enabled).SelectMany(d => d.Values)).Distinct(StringComparer.Ordinal).ToArray();
        if (enabled) Redactor.ValidateDictionary(active); Commit(state with { Dictionaries = dictionaries });
    }
    public void Delete(string id) => Commit(state with { Dictionaries = state.Dictionaries.Where(d => d.Id != id).ToList() });
}

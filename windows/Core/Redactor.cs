using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalRedact;

public sealed class ProcessingException(string message) : Exception(message);

public sealed class Redactor
{
    private record Rule(string Kind, Regex Pattern, int Group = 0);
    private record Hit(int Start, int Length, string Kind, int Priority, string? Field = null, string? Reason = null, ClassifiedCategory? Category = null, FragmentTag? Fragment = null)
    {
        public int End => Start + Length;
    }

    public record Edit(int Start, int Length, string Replacement);
    public record Finding(int Start, int Length, string Kind);
    public const int MaxInputBytes = 16 * 1024 * 1024;
    public const int DictionaryLimit = 500;
    internal static Regex Pattern(string expression) =>
        new(expression, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(3));

    private const string PhoneStart = """(?<![\p{L}\p{N}_+.])""";
    private const string PhoneEnd = """(?![\p{L}\p{N}_]|[.\-‐‑–—−][0-9])""";
    private const string PhoneSpace = """[ \t\u00a0\u202f]""";
    private const string PhoneSeparator = """[-‐‑–—− \t\u00a0\u202f]""";
    private const string AreaCode = """[3489][0-9]{2}""";
    private static readonly string PhoneGap = PhoneSeparator + """{0,3}""";
    private static readonly string LocalPhone = """[0-9]{3}""" + PhoneGap + """[0-9]{2}""" + PhoneGap + """[0-9]{2}""";
    private static readonly string CodedPhone = """(?:\(""" + AreaCode + """\)|""" + AreaCode + """)""" + PhoneGap + LocalPhone;
    private static readonly string ExtensionNumber = """(?:""" + PhoneSpace + """{0,4}[,;]?""" + PhoneSpace + """{0,4}(?:доб(?:авочный)?\.?|ext\.?|extension|доп\.?|[xх#])""" + PhoneSpace + """{0,3}[:=]?""" + PhoneSpace + """{0,3}[0-9]{1,6})?""";
    private static readonly Rule[] Rules = [
        new("EMAIL", Pattern("""(?i)(?<![\w.+-])[\w.!#$%&'*+/=?^\x60{|}~-]+@[a-z0-9-]+(?:\.[a-z0-9-]+)+(?![\w-])""")),
        new("MAC", Pattern("""(?i)(?<![\w:])([0-9a-f]{2}([:-]))(?:[0-9a-f]{2}\2){4}[0-9a-f]{2}(?![\w:])""")),
        new("IP", Pattern("""(?<![\w.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?!\w|\.[\w.])""")),
        new("IP", Pattern("""(?i)(?<![\w:])(?:[0-9a-f]{0,4}:){2,7}(?:[0-9]{1,3}(?:\.[0-9]{1,3}){3}|[0-9a-f]{0,4})(?:%[\w.-]+)?(?![\w:])""")),
        new("URL", Pattern("""(?i)\b(?:https?|ftp)://((?:\[[0-9a-f:.%\w-]+\][^\s<>"'\[\],;]*|[^\s<>"'\[\],;]+))"""), 1),
        new("PHONE", Pattern("""(?i)(?<![\w+])\+[1-9](?:[-‐‑–—− ()\u00a0\u202f]{0,3}[0-9]){9,14}""" + ExtensionNumber + PhoneEnd)),
        new("DOMAIN", Pattern("""(?i)(?<![\w.-])(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?:[a-z]{2,63})(?![\w-])""")),
        new("VALUE", Pattern("""(?i)\b(user(?:name)?|login|account(?:_id)?|tenant(?:_id)?|hostname|host|server|password|passwd|secret|token|api[_-]?key|organization|project|client[_-]?id)\s*[:=][ \t]*(?:"([^"\r\n]+)"|'([^'\r\n]+)'|([^\s<>"',;|\]}]+))"""), 2),
        new("PHONE", Pattern("""(?i)""" + PhoneStart + """(?:\+?7|8)""" + PhoneGap + CodedPhone + ExtensionNumber + PhoneEnd)),
        new("PHONE", Pattern("""(?i)(?<![\p{L}\p{N}_])(?:тел(?:ефон)?\.?|телефонный""" + PhoneSpace + """+номер|phone|mobile|моб\.?)""" + PhoneSpace + """{0,8}[:=]""" + PhoneSpace + """{0,8}(""" + CodedPhone + ExtensionNumber + """)""" + PhoneEnd), 1),
        new("PHONE", Pattern("""(?i)""" + PhoneStart + """(?:\(""" + AreaCode + """\)""" + PhoneGap + """|""" + AreaCode + PhoneSeparator + """{1,3})""" + LocalPhone + ExtensionNumber + PhoneEnd)),
        new("ORG", OrganizationDictionary.Expression),
        new("ORG", Pattern("""(?i)(?<![\p{L}\p{N}_])(?:публичное акционерное общество|открытое акционерное общество|закрытое акционерное общество|акционерное общество|общество с ограниченной ответственностью|пао|оао|зао|ао|ооо)[ \t\u00a0\u202f]{1,8}(?:«[^»\r\n]{1,120}»|“[^”\r\n]{1,120}”|"[^"\r\n]{1,120}")""")),
    ];

    private static readonly HashSet<string> FileSuffixes = ["log", "txt", "csv", "json", "xlsx", "exe", "dll", "conf", "xml"];
    private static readonly HashSet<string> Fields = [
        "email", "emailaddress", "phone", "phonenumber", "mobile", "mobilephone", "телефонныйномер", "номертелефона", "мобильныйтелефон", "user", "username", "login", "fullname",
        "firstname", "lastname", "фио", "имя", "фамилия", "отчество", "middlename", "patronymic", "телефон", "почта",
        "hostname", "host", "server", "domain", "ip", "ipaddress", "mac", "macaddress", "organization", "company",
        "организация", "companyname", "названиеорганизации", "project", "tenant", "tenantid", "account", "accountid", "clientid", "password", "passwd",
        "secret", "token", "apikey", "contractnumber"
    ];

    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    private readonly Regex? dictionary;
    private readonly Regex internalMarker;
    private readonly Regex markerBody;
    private readonly HashSet<string> literals;
    private readonly LabelSequence sequence = new();
    private readonly FormatShapes shapes = new();
    private readonly HashSet<string> knownShapes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RestoreAlias> formatValues = new(StringComparer.Ordinal);
    internal Dictionary<string, RestoreAlias> SavedAliases { get; } = new(StringComparer.Ordinal);
    public string ValueType { get; set; } = "string";
    internal bool TryShape(string text, out RestoreAlias alias) {
        var m = internalMarker.Match(text);
        if (m.Success && m.Index == 0 && m.Length == text.Length && formatValues.TryGetValue(m.Groups[1].Value, out var result) && (FormatShapes.IsShape(labelActions.GetValueOrDefault(m.Groups[1].Value, "")) || labelActions.GetValueOrDefault(m.Groups[1].Value) == "panMask")) { alias = result; return true; }
        alias = null!; return false;
    }
    internal bool KnownShape(string text) => knownShapes.Contains(text);

    private readonly string? batchId;
    private readonly Dictionary<string, string> originals = new(StringComparer.Ordinal);
    private readonly HashSet<string> currentLabels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> currentCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> currentContexts = new(StringComparer.Ordinal);
    private Regex? additional;
    public HashSet<string> Excluded { get; private set; } = new(StringComparer.Ordinal);
    public EntityContext Context { get; set; } = new();
    public WorkControl? Control { get; set; }
    public Action<string, int, int, string>? Observe { get; set; }
    public Action<string, PlannedFinding>? ObservePlan { get; set; }
    public ProcessingProfile Profile { get; }
    public FragmentSettings Fragments { get; }
    public string PolicyStamp { get; }
    private FragmentSession? fragmentScope;
    public bool UnclosedFragmentDetected { get; private set; }
    public IDisposable BeginFragmentScope(bool paragraph = false) {
        if (fragmentScope is not null) return new ScopeLease(() => {});
        var scope = fragmentScope = new(Fragments, paragraph);
        return new ScopeLease(() => { if (scope.Finish() is { } issue) { Audit.AddUnverified(issue); UnclosedFragmentDetected = true; } fragmentScope = null; });
    }
    private sealed class ScopeLease(Action close) : IDisposable { private Action? finish = close; public void Dispose() { var action = finish; finish = null; action?.Invoke(); } }
    public bool IsSensitiveField(string? field) => SensitiveField(field) || FragmentCatalog.FieldKind(field, Fragments) is not null;
    public string StrictField(string first, string second) {
        var a = PolicyCatalog.Classify(FragmentCatalog.FieldKind(first, Fragments) ?? FieldKind(first), first);
        var b = PolicyCatalog.Classify(FragmentCatalog.FieldKind(second, Fragments) ?? FieldKind(second), second);
        return PolicyCatalog.ProtectionRank(b.Protection) > PolicyCatalog.ProtectionRank(a.Protection) || PolicyCatalog.ProtectionRank(a.Protection) == PolicyCatalog.ProtectionRank(b.Protection) && b.Required && !a.Required ? second : first;
    }
    public PolicyAudit Audit { get; private set; }
    public string Location { get => Audit.CurrentLocation; set => Audit.CurrentLocation = value; }
    private readonly Dictionary<string, string> labelActions = new(StringComparer.Ordinal);
    internal Dictionary<string, string> SavedOriginals { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);

    public Redactor(IEnumerable<string> values) : this(values, null, null, null) { }
    public Redactor(IEnumerable<string> values, string profileId) : this(values, null, profileId) { }
    public Redactor(IEnumerable<string> values, string profileId, FragmentSettings fragments) : this(values, null, profileId, fragments) { }

    internal Redactor(IEnumerable<string> values, string? batchId, string? profileId = null, FragmentSettings? fragments = null)
    {
        Profile = PolicyCatalog.GetProfile(profileId); Fragments = FragmentCatalog.Snapshot(fragments); PolicyStamp = PolicyCatalog.Stamp(Profile.Id, Fragments);
        if (batchId is not null && !Profile.AllowRestoration) throw new ProcessingException("Выбранный профиль не допускает создание карты восстановления.");
        Audit = new(Profile.Id, Fragments);
        this.batchId = batchId;
        literals = values.Where(v => v.Length != 0).ToHashSet(StringComparer.Ordinal);
        ValidateDictionary(literals);
        dictionary = literals.Count == 0 ? null : Pattern(
            string.Join("|", literals.OrderByDescending(v => v.Length).ThenBy(v => v, StringComparer.Ordinal).Select(Regex.Escape)));
        markerBody = Pattern("REDACTED_" + nonce + "_([A-Z]+_[1-9][0-9]*(?:_V[1-9][0-9]*)?)");
        internalMarker = Pattern("<" + markerBody + ">");
    }

    public static void ValidateDictionary(IReadOnlyCollection<string> values)
    {
        if (values.Count > DictionaryLimit || values.Any(v => v is null || Encoding.UTF8.GetByteCount(v) > 512 || v.Any(IsNewline)))
            throw new ProcessingException("Словарь поддерживает до 500 однострочных значений длиной до 512 байт.");
    }

    internal static bool IsNewline(char value) => value is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029' or '\v' or '\f';

    public static bool SensitiveField(string? field) => field is not null &&
        (SensitiveDetails.Kind(field) is not null || SensitiveNumbers.Kind(field) is not null || Fields.Contains(SensitiveNumbers.NormalizeField(field)));

    public static string FieldKind(string? field) => SensitiveDetails.Kind(field) ?? SensitiveNumbers.Kind(field) ??
        (field is null ? "VALUE" : SensitiveNumbers.NormalizeField(field) switch {
            "fullname" or "фио" => "NAME",
            "organization" or "company" or "организация" or "companyname" or "названиеорганизации" => "ORG",
            _ => "VALUE"
        });

    public void ConfigureReview(IEnumerable<string>? excluded = null, IEnumerable<string>? added = null)
    {
        Excluded = (excluded ?? []).ToHashSet(StringComparer.Ordinal);
        var values = (added ?? []).Where(s => s.Length > 0).Distinct().ToArray();
        ValidateDictionary(values);
        additional = values.Length == 0 ? null : Pattern(string.Join('|', values.OrderByDescending(v => v.Length).Select(Regex.Escape)));
    }

    private static bool ValidIp(string text)
    {
        if (text.Contains(':'))
            return IPAddress.TryParse(text.Split('%')[0], out var address)
                && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
        return text.Split('.').All(v => int.TryParse(v, out int octet) && octet <= 255);
    }

    private List<Hit> FindRaw(string text, string? field = null, FragmentRegion[]? fragments = null)
    {
        Control?.Check();
        var candidates = new List<Hit>();
        foreach (var f in fragments ?? []) candidates.Add(new(f.Start, f.Length, f.Kind, -10, field, "Целый конфиденциальный фрагмент. Частичные исключения недоступны.", Fragment: f.Tag));
        if (SensitiveField(field) && !string.IsNullOrWhiteSpace(text) && !text.Any(IsNewline))
            candidates.Add(new Hit(0, text.Length, FieldKind(field), 8, field));
        if (dictionary is not null)
            foreach (Match match in dictionary.Matches(text))
                candidates.Add(new Hit(match.Index, match.Length, "CUSTOM", 1, field));
        if (additional is not null)
            foreach (Match match in additional.Matches(text))
                candidates.Add(new Hit(match.Index, match.Length, "CUSTOM", 0, field));

        for (var index = 0; index < Rules.Length; index++)
        {
            var rule = Rules[index];
            foreach (Match match in rule.Pattern.Matches(text))
            {
                Group group = rule.Group == 2
                    ? new[] { match.Groups[2], match.Groups[3], match.Groups[4] }.First(g => g.Success)
                    : match.Groups[rule.Group];
                if (rule.Kind == "IP" && !ValidIp(group.Value)) continue;
                if (rule.Kind == "DOMAIN" && FileSuffixes.Contains(group.Value[(group.Value.LastIndexOf('.') + 1)..].ToLowerInvariant())) continue;
                candidates.Add(new Hit(group.Index, group.Length, rule.Kind, index + 2, field ?? (rule.Group == 2 ? match.Groups[1].Value : null)));
            }
        }
        foreach (var range in PersonNames.Find(text))
            candidates.Add(new Hit(range.Start, range.Length, "NAME", 7, field));
        candidates.AddRange(SensitiveDetails.Find(text, field).Select(n => new Hit(n.Start, n.Length, n.Kind, -1, field, n.Reason)));
        candidates.AddRange(SensitiveNumbers.Find(text, field).Select(n => new Hit(n.Start, n.Length, n.Kind, 0, field, n.Reason)));

        var required = candidates.Select(h => (Hit: h, Category: PolicyCatalog.Classify(h.Kind, h.Field))).Where(v => v.Category.Required || v.Category.Protection is not null || v.Hit.Fragment is not null).OrderBy(v => v.Hit.Start).ToArray();
        int requiredIndex = 0;
        var accepted = new List<Hit>();
        var markers = text.Contains(nonce, StringComparison.Ordinal) ? internalMarker.Matches(text) : null;
        var markerIndex = 0;
        var end = 0;
        foreach (var hit in candidates.OrderBy(h => h.Start).ThenByDescending(h => h.Length).ThenBy(h => h.Priority))
        {
            if (hit.Start < end || hit.Length == 0) continue;
            if (markers is not null)
            {
                while (markerIndex < markers.Count && markers[markerIndex].Index + markers[markerIndex].Length <= hit.Start)
                    markerIndex++;
                if (markerIndex < markers.Count && markers[markerIndex].Index < hit.End) continue;
            }
            var category = PolicyCatalog.Classify(hit.Kind, hit.Field);
            while (requiredIndex < required.Length && required[requiredIndex].Hit.End <= hit.Start) requiredIndex++;
            var inherited = new List<ClassifiedCategory>(); FragmentTag? inheritedFragment = hit.Fragment;
            for (int r = requiredIndex; r < required.Length && required[r].Hit.Start < hit.End; r++)
                if (required[r].Hit.End > hit.Start) { inherited.Add(required[r].Category); inheritedFragment ??= required[r].Hit.Fragment; }
            if (inherited.Count > 0) category = category with {
                Required = category.Required || inherited.Any(c => c.Required),
                Protection = inherited.Select(c => c.Protection).Append(category.Protection).Aggregate((string?)null, PolicyCatalog.StrongerProtection),
                Requirements = category.Requirements.Concat(inherited.SelectMany(c => c.Requirements)).Distinct().ToArray(),
                Confidentiality = category.Confidentiality.Concat(inherited.SelectMany(c => c.Confidentiality)).Distinct().ToArray()
            };
            accepted.Add(hit with { Category = category, Fragment = inheritedFragment });
            end = hit.End;
        }
        return accepted;
    }

    private IReadOnlyList<DetectedValue> DetectRaw(string text, string? field, FragmentRegion[]? fragments) => FindRaw(text, field, fragments).Select(hit => {
        var entity = Context.Match(text.Substring(hit.Start, hit.Length), hit.Kind);
        return new DetectedValue(hit.Start, hit.Length, hit.Kind, hit.Category!, entity.Key, hit.Reason ?? entity.Note ?? Review.MatchReason(hit.Kind), hit.Fragment);
    }).ToArray();
    public IReadOnlyList<DetectedValue> Detect(string text, string? field = null) => CreatePlan(text, field).Findings.Select(f => f.Detection).ToArray();
    public ProcessingPlan CreatePlan(string text, string? field = null, bool includeFragments = true, string? forcedFragment = null, bool useScope = true, FragmentTag? forcedTag = null) {
        var session = includeFragments ? useScope && fragmentScope is not null ? fragmentScope : new FragmentSession(Fragments) : null;
        var scan = session?.Preview(text, field, forcedFragment, finish: session != fragmentScope);
        if (forcedTag is not null && scan is not null) scan = scan with { Regions = scan.Regions.Select(r => r with { Tag = forcedTag }).ToArray() };
        return ProcessingPlanner.Create(text, DetectRaw(text, field, scan?.Regions), Profile.Id, Excluded, field, Location, Fragments, PolicyStamp) with {
            FragmentScan = scan, FragmentSession = session == fragmentScope ? session : null
        };
    }
    private void CommitFragments(ProcessingPlan plan) {
        if (plan.FragmentScan is not { } scan) return;
        if (plan.FragmentSession is not null && !ReferenceEquals(plan.FragmentSession, fragmentScope)) throw new ProcessingException("Область блока изменилась. Повторите поиск.");
        plan.FragmentSession?.Commit(scan);
        foreach (var issue in scan.Issues) Audit.AddUnverified(issue);
        if (plan.FragmentSession is null && scan.Next.Active is not null) UnclosedFragmentDetected = true;
    }
    public bool HasMatch(string text)
    { var plan = CreatePlan(text, useScope: false); plan.EnsureAllowed(); return plan.Findings.Any(f => f.Included); }
    public IEnumerable<(int Start, int Length)> Ranges(string text)
    {
        var plan = CreatePlan(text); plan.EnsureAllowed(); CommitFragments(plan);
        foreach (var item in plan.Findings)
        {
            Audit.Record(item, pdf: true);
            if (!item.Included) continue;
            Observe?.Invoke(text, item.Detection.Start, item.Detection.Length, item.Detection.Kind); ObservePlan?.Invoke(text, item);
            yield return (item.Detection.Start, item.Detection.Length);
        }
    }
    public List<Finding> Findings(string text, string? field = null) => CreatePlan(text, field).Findings.Where(f => f.Included)
        .Select(f => new Finding(f.Detection.Start, f.Detection.Length, f.Detection.Kind)).ToList();
    public List<Edit> Edits(string text, string? field = null) => ApplyPlan(text, CreatePlan(text, field));
    public List<Edit> ApplyPlan(string text, ProcessingPlan plan)
    {
        Control?.Check();
        if (plan.PolicyStamp != PolicyStamp || plan.Fingerprint != Review.Fingerprint(Encoding.UTF8.GetBytes(text)))
            throw new ProcessingException("Текст или профиль изменился после построения плана. Повторите поиск.");
        plan.EnsureAllowed(); CommitFragments(plan); Audit.ObserveField(plan);
        var changes = new List<Edit>();
        foreach (var item in plan.Findings)
        {
            if (!item.Included) { Audit.Record(item); continue; }
            var hit = item.Detection;
            string value = text.Substring(hit.Start, hit.Length);
            string action = item.Action; RestoreAlias? synthetic = null;
            if (FormatShapes.IsShape(action)) {
                var generated = shapes.Get(value, hit.Kind, action == "shapeFirst", ValueType);
                if (generated.Value is null) { action = "constant"; Audit.AddUnverified(generated.Reason!); }
                else synthetic = new(generated.Value, ValueType);
            } else if (action == "panMask") synthetic = new(FormatShapes.PanMask(value), "string");
            Audit.Record(item with { Action = action });
            Observe?.Invoke(text, hit.Start, hit.Length, hit.Kind); ObservePlan?.Invoke(text, item with { Action = action });
            if (action == "zero") { Count(hit.Kind, 1); changes.Add(new(hit.Start, hit.Length, hit.Fragment is null ? "" : FragmentCatalog.KeepLineBreaks(value, ""))); continue; }
            string label;
            if (action == "constant") label = "REMOVED_1";
            else {
                string digest = Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(FormatShapes.IsShape(action) || action == "panMask" ? hit.Kind + "|" + ValueType + "|" + action + "|" + value : value)).AsSpan(0, 12));
                label = sequence.Label(digest, hit.Kind, hit.EntityKey, candidate => value == $"<{candidate}>" || literals.Contains($"<{candidate}>"));
            }
            labelActions[label] = action;
            if (synthetic is not null) { formatValues[label] = synthetic; knownShapes.Add(synthetic.Value); }
            if (batchId is not null && (action == "identifier" || FormatShapes.IsShape(action)))
            {
                originals[label] = value; currentLabels.Add(label);
                currentCounts[label] = currentCounts.GetValueOrDefault(label) + 1;
                if (!currentContexts.ContainsKey(label)) currentContexts.Add(label, ProcessingPlanner.SanitizedContext(item));
            }
            Count(hit.Kind, 1);
            string replacement = $"<REDACTED_{nonce}_{label}>";
            if (hit.Fragment is not null) replacement = FragmentCatalog.KeepLineBreaks(value, hit.Fragment.Start ? replacement : "");
            changes.Add(new(hit.Start, hit.Length, replacement));
        }
        return changes;
    }
    internal void BeginFile() { currentLabels.Clear(); currentCounts.Clear(); currentContexts.Clear(); Audit = new(Profile.Id, Fragments); fragmentScope = null; UnclosedFragmentDetected = false; }
    internal RestoreManifest Manifest(string path, string? fingerprint = null) => new(path.Replace('\\', '/'), new(currentCounts), new(currentContexts), fingerprint);

    internal void RecordSavedFile()
    {
        foreach (var label in currentLabels) { SavedOriginals.TryAdd(label, originals[label]); if (formatValues.TryGetValue(label, out var alias)) SavedAliases.TryAdd(label, alias); }
    }

    public void Count(string kind, int count) { if (count > 0) Counts[kind] = Counts.GetValueOrDefault(kind) + count; }

    public string Transform(string text, string? field = null, bool verify = false, string? forcedFragment = null, FragmentTag? forcedTag = null)
    {
        Control?.Check();
        if (SensitiveField(field) && text.Any(IsNewline) && forcedFragment is null && FragmentCatalog.FieldKind(field, Fragments) is null)
            return Plain(text, verify, field);
        if (verify)
        {
            if (KnownShape(text)) return text;
            var plan = CreatePlan(text, field, includeFragments: false); plan.EnsureAllowed();
            if (plan.Findings.Any(f => f.Included)) throw new ProcessingException("При повторной проверке обнаружено остаточное совпадение.");
            return text;
        }
        var edits = ApplyPlan(text, CreatePlan(text, field, forcedFragment: forcedFragment, forcedTag: forcedTag));
        if (edits.Count == 0) return text;
        var result = new StringBuilder(text.Length);
        var offset = 0;
        foreach (var edit in edits)
        {
            result.Append(text, offset, edit.Start - offset).Append(edit.Replacement);
            offset = edit.Start + edit.Length;
        }
        return result.Append(text, offset, text.Length - offset).ToString();
    }

    public string Plain(string text, bool verify = false, string? field = null)
    {
        using var scope = verify ? null : BeginFragmentScope();
        var result = verify ? null : new StringBuilder(text.Length);
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (!IsNewline(text[i])) continue;
            var line = Transform(text[start..i], field, verify);
            result?.Append(line).Append(text[i]);
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                i++;
                result?.Append('\n');
            }
            start = i + 1;
        }
        var final = Transform(text[start..], field, verify);
        return result?.Append(final).ToString() ?? text;
    }

    public string DisplayJson(string text) {
        text = internalMarker.Replace(text, m => {
            if (!formatValues.TryGetValue(m.Groups[1].Value, out var alias)) return m.Value;
            string quoted = System.Text.Json.JsonSerializer.Serialize(alias.Value, PolicyCatalog.JsonOptions);
            return quoted[1..^1];
        });
        return Display(text);
    }
    public string Display(string text) {
        if (!text.Contains(nonce, StringComparison.Ordinal)) return text;
        text = internalMarker.Replace(text, m => formatValues.TryGetValue(m.Groups[1].Value, out var alias) ? alias.Value : m.Value);
        text = System.Text.RegularExpressions.Regex.Replace(text, "&lt;" + markerBody + "&gt;", m => {
            var body = markerBody.Match(m.Value); return formatValues.TryGetValue(body.Groups[1].Value, out var a) ? System.Security.SecurityElement.Escape(a.Value)! : m.Value;
        }, System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(3));
        return markerBody.Replace(text, match => { string label = match.Groups[1].Value; return labelActions.GetValueOrDefault(label) == "constant" ? "REMOVED" : batchId is null ? label : label + "_" + batchId; });
    }

    public string Text(string input)
    {
        if (Encoding.UTF8.GetByteCount(input) > MaxInputBytes)
            throw new ProcessingException("Размер текста превышает 16 МиБ.");
        Context = EntityContext.FromTexts([input]);
        var output = Plain(input);
        Plain(output, verify: true);
        return Display(output);
    }

    public static string[] DictionaryLines(string input) =>
        Regex.Split(input, "[\r\n\u0085\u2028\u2029\v\f]+").Where(v => v.Length > 0).ToArray();
}

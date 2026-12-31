using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace LocalRedact;

public static class Office
{
    private static readonly Regex PartName = Redactor.Pattern(@"^(?:\[Content_Types\]\.xml|[a-zA-Z0-9_.%+/-]+)$");
    private static readonly Regex ExcelParts = Redactor.Pattern(@"^(?:\[Content_Types\]\.xml|_rels/\.rels|docProps/(?:core|app)\.xml|xl/(?:workbook\.xml|styles\.xml|sharedStrings\.xml|calcChain\.xml|_rels/workbook\.xml\.rels|worksheets/sheet[0-9]+\.xml|theme/theme[0-9]+\.xml))$");
    private static readonly Regex WordParts = Redactor.Pattern(@"^(?:\[Content_Types\]\.xml|_rels/\.rels|docProps/(?:core|app)\.xml|word/(?:document|styles|stylesWithEffects|settings|webSettings|numbering|fontTable|footnotes|endnotes|comments|header[0-9]+|footer[0-9]+|theme/theme[0-9]+)\.xml|word/_rels/[A-Za-z0-9]+\.xml\.rels)$");
    private static readonly Regex CellRef = Redactor.Pattern(@"^([A-Z]{1,3})([1-9][0-9]{0,6})$");
    private static readonly Regex RowRef = Redactor.Pattern(@"^[A-Z]{0,3}([1-9][0-9]{0,6})$");
    private static readonly Regex ExcelEscape = Redactor.Pattern(@"(?i)_x[0-9a-f]{4}_");
    private static readonly Regex ExternalFormula = Redactor.Pattern(@"(?i)\b(?:HYPERLINK|WEBSERVICE|RTD|DDE|STOCKHISTORY|IMAGE)\s*\(|\[[^\]]+\][^!]*!|\|");
    private static readonly HashSet<string> Properties = [
        "creator", "lastModifiedBy", "Company", "Manager", "title", "subject",
        "description", "keywords", "category", "identifier", "HyperlinkBase"
    ];
    private static readonly HashSet<string> ExtraElements = [
        "extLst", "AlternateContent", "oleObjects", "oleObject", "controls", "legacyDrawing", "legacyDrawingHF",
        "picture", "drawing", "externalReferences", "hyperlink", "tableParts", "pivotParts", "dataValidation",
        "conditionalFormatting"
    ];

    private static IEnumerable<XElement> Named(this XContainer node, string name) => node.Elements().Where(e => e.Name.LocalName == name);
    private static string? Attr(this XElement node, string name) => node.Attribute(name)?.Value;
    private static string? LinkId(this XElement node) => node.Attributes().FirstOrDefault(a =>
        a.Name.LocalName == "id" && a.Name.NamespaceName.EndsWith("/relationships", StringComparison.Ordinal))?.Value;

    private sealed class Package : IDisposable
    {
        private readonly ZipArchive archive;
        private readonly Dictionary<string, ZipArchiveEntry> entries;
        private int bytesRead;
        public IEnumerable<string> Parts => entries.Keys;

        public Package(byte[] input)
        {
            archive = new ZipArchive(new MemoryStream(input), ZipArchiveMode.Read);
            entries = new(StringComparer.Ordinal);
            try
            {
                if (archive.Entries.Count > 512 || archive.Entries.Sum(e => e.Length) > 128 * 1024 * 1024)
                    throw new ProcessingException("Архив Office превышает допустимый размер.");
                foreach (var entry in archive.Entries)
                {
                    var name = entry.FullName;
                    if (!PartName.IsMatch(name) || name.StartsWith('/') || name.Contains("//") ||
                        name.Split('/').Any(p => p is "." or ".."))
                        throw new ProcessingException("В архиве Office недопустимое имя части.");
                    if (name.EndsWith('/')) continue;
                    if (!entries.TryAdd(name, entry)) throw new ProcessingException("В архиве Office есть повторяющаяся часть.");
                }
            }
            catch { archive.Dispose(); throw; }
        }

        public bool Has(string part) => entries.ContainsKey(part);

        public XDocument Xml(string part)
        {
            if (!entries.TryGetValue(part, out var entry)) throw new ProcessingException("В архиве отсутствует обязательная часть.");
            if (entry.Length > 8 * 1024 * 1024 || entry.Length + bytesRead > 32 * 1024 * 1024)
                throw new ProcessingException("XML документа превышает допустимый размер.");
            bytesRead += checked((int)entry.Length);
            using var stream = entry.Open();
            var content = new byte[checked((int)entry.Length)];
            stream.ReadExactly(content);
            if (stream.ReadByte() != -1) throw new ProcessingException("Размер части Office не совпадает с описанием архива.");
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024
            };
            try
            {
                using var data = new MemoryStream(content, writable: false);
                using (var scan = XmlReader.Create(data, settings))
                    while (scan.Read())
                        if (scan.Depth > 128) throw new ProcessingException("В XML документа слишком много уровней вложенности.");
                data.Position = 0;
                using var reader = XmlReader.Create(data, settings);
                return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            }
            catch (XmlException) { throw new ProcessingException("Некорректный XML в документе Office."); }
        }

        public byte[] Save(Dictionary<string, XDocument> updates, Redactor? redactor = null, HashSet<string>? remove = null)
        {
            using var output = new MemoryStream();
            using (var result = new ZipArchive(output, ZipArchiveMode.Create, true))
            {
                foreach (var (name, source) in entries)
                {
                    if (remove?.Contains(name) == true) continue;
                    var target = result.CreateEntry(name, CompressionLevel.Fastest);
                    using var dest = target.Open();
                    if (updates.TryGetValue(name, out var xml))
                    {
                        if (xml.Declaration is not null) xml.Declaration.Encoding = "UTF-8";
                        var text = xml.ToString(SaveOptions.DisableFormatting);
                        if (redactor is not null) text = redactor.Display(text);
                        _ = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
                        dest.Write(Encoding.UTF8.GetBytes(text));
                    }
                    else
                    {
                        using var original = source.Open();
                        byte[] buffer = new byte[65_536];
                        long remaining = source.Length;
                        while (remaining > 0)
                        {
                            int amount = (int)Math.Min(remaining, buffer.Length);
                            original.ReadExactly(buffer.AsSpan(0, amount));
                            dest.Write(buffer.AsSpan(0, amount));
                            remaining -= amount;
                        }
                        if (original.ReadByte() != -1)
                            throw new ProcessingException("Размер части Office не совпадает с описанием архива.");
                    }
                }
            }
            var data = output.ToArray();
            using var check = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
            if (check.Entries.Count != entries.Count - (remove?.Count ?? 0))
                throw new ProcessingException("Состав выходного архива не прошёл проверку.");
            return data;
        }

        public void Dispose() => archive.Dispose();
    }

    private static EntityContext ReadContext(byte[] bytes, bool word, WorkControl? control)
    {
        using var package = new Package(bytes);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in package.Parts.Where(p => word
            ? WordParts.IsMatch(p) && p.StartsWith("word/", StringComparison.Ordinal) && !p.EndsWith(".rels") && !p.Contains("/theme/")
            : p == "xl/sharedStrings.xml" || ExcelParts.IsMatch(p) && p.StartsWith("xl/worksheets/", StringComparison.Ordinal) && p.EndsWith(".xml")))
        {
            control?.Check();
            if (package.Xml(part).Root is not { } root) continue;
            foreach (var element in root.DescendantsAndSelf().Where(e => word ? e.Name.LocalName == "p" : e.Name.LocalName is "si" or "is"))
            {
                var text = string.Concat(element.Descendants().Where(e => e.Name.LocalName is "t" or "delText").Select(e => e.Value));
                foreach (var name in EntityContext.Names(text)) names.Add(name);
            }
        }
        return new(names);
    }

    private static string? Resolve(string source, string target)
    {
        target = Uri.UnescapeDataString(target);
        if (target.IndexOfAny([':', '\\', '?', '#']) >= 0) return null;
        var segments = target.StartsWith('/') ? [] : source.Split('/').SkipLast(1).ToList();
        foreach (var item in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (item == "..")
            {
                if (segments.Count == 0) return null;
                segments.RemoveAt(segments.Count - 1);
            }
            else if (item != ".") segments.Add(item);
        }
        return string.Join("/", segments);
    }

    private static void CleanProperties(XElement root, Redactor redactor)
    {
        foreach (var property in root.Elements())
        {
            var value = property.Value;
            if (Properties.Contains(property.Name.LocalName) && value.Length != 0)
                property.Value = redactor.Transform(value, "organization");
            else if (!property.HasElements && redactor.HasMatch(value))
                property.Value = redactor.Transform(value);
        }
    }

    private static void ChangeRuns(XElement[] nodes, Redactor redactor, string? field = null, string? fragmentKind = null, FragmentTag? fragmentTag = null)
    {
        if (nodes.Length == 0) return;
        string joined = string.Concat(nodes.Select(n => n.Value));
        if (redactor.IsSensitiveField(field) && joined.Any(Redactor.IsNewline) && fragmentKind is null)
        {
            var multiline = redactor.Plain(joined, field: field);
            redactor.Plain(multiline, true, field);
            if (multiline != joined)
            {
                nodes[0].Value = multiline;
                foreach (var node in nodes.Skip(1)) node.Value = "";
            }
            return;
        }
        var changes = redactor.ApplyPlan(joined, redactor.CreatePlan(joined, field, forcedFragment: fragmentKind, forcedTag: fragmentTag));
        ApplyRuns(nodes, changes, text => redactor.Transform(text, field, true));
    }

    private static void ApplyRuns(XElement[] nodes, List<Redactor.Edit> changes, Action<string>? verify = null)
    {
        if (changes.Count == 0) return;
        var offsets = new int[nodes.Length + 1];
        var buffers = nodes.Select(n => new StringBuilder(n.Value)).ToArray();
        for (int i = 0; i < nodes.Length; i++) offsets[i + 1] = offsets[i] + buffers[i].Length;
        int last = nodes.Length - 1;
        foreach (var edit in changes.AsEnumerable().Reverse())
        {
            var end = edit.Start + edit.Length;
            while (last > 0 && offsets[last] >= end) last--;
            for (var index = last; index >= 0 && offsets[index + 1] > edit.Start; index--)
            {
                var a = Math.Max(edit.Start, offsets[index]);
                var b = Math.Min(end, offsets[index + 1]);
                if (a >= b) continue;
                var local = a - offsets[index];
                buffers[index].Remove(local, b - a);
                if (a == edit.Start) buffers[index].Insert(local, edit.Replacement);
            }
        }
        verify?.Invoke(string.Concat(buffers.Select(v => v.ToString())));
        for (var i = 0; i < nodes.Length; i++)
        {
            var value = buffers[i].ToString();
            if (nodes[i].Value == value) continue;
            nodes[i].Value = value;
            if (value.Length != 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])))
                nodes[i].SetAttributeValue(XNamespace.Xml + "space", "preserve");
        }
    }

    public static FileResult Word(byte[] input, Redactor redactor)
    {
        redactor.Context = ReadContext(input, true, redactor.Control);
        using var package = new Package(input);
        if (!package.Has("word/document.xml") || !package.Has("[Content_Types].xml") || !package.Has("_rels/.rels"))
            throw new ProcessingException("В архиве отсутствуют обязательные части Word.");
        var removed = package.Parts.Where(p => p.StartsWith("customXml/") || p.StartsWith("docProps/thumbnail") ||
            p is "docProps/meta.xml" or "docProps/custom.xml").ToHashSet(StringComparer.Ordinal);
        var updates = new Dictionary<string, XDocument>();
        var issues = new SortedSet<string>(StringComparer.Ordinal);
        int links = 0;
        foreach (var part in package.Parts.Where(p => !removed.Contains(p)))
        {
            redactor.Control?.Check();
            if (part.StartsWith("word/media/"))
            {
                issues.Add("Рисунки оставлены без изменений. Текст внутри рисунков не проверен.");
                continue;
            }
            if (!WordParts.IsMatch(part)) throw new ProcessingException("Word содержит вложение или неподдерживаемую часть.");
            var xml = package.Xml(part);
            var root = xml.Root ?? throw new ProcessingException("Некорректная структура документа Word.");
            if (part == "word/document.xml" && root.Name.LocalName != "document")
                throw new ProcessingException("Некорректная структура документа Word.");
            if (part.EndsWith(".rels"))
            {
                string source = part == "_rels/.rels" ? "" : "word/" + part["word/_rels/".Length..^".rels".Length];
                foreach (var link in root.Named("Relationship").ToArray())
                {
                    if (string.Equals(link.Attr("TargetMode"), "external", StringComparison.OrdinalIgnoreCase))
                    {
                        if (link.Attr("Type")?.EndsWith("/hyperlink") != true)
                            throw new ProcessingException("Word содержит внешний шаблон или другой внешний ресурс.");
                        link.SetAttributeValue("Target", "https://example.invalid/");
                        links++;
                    }
                    else if (link.Attr("Target") is { } target && Resolve(source, target) is { } path && removed.Contains(path))
                        link.Remove();
                }
            }
            else if (part == "[Content_Types].xml")
            {
                foreach (var item in root.Named("Override").ToArray())
                    if (item.Attr("PartName") is { } target && Resolve("", target) is { } path && removed.Contains(path))
                        item.Remove();
            }
            else if (part.StartsWith("docProps/")) { redactor.Location = "Word · свойства"; CleanProperties(root, redactor); }
            else { redactor.Location = "Word · часть " + (updates.Count + 1); CleanWord(root, redactor, issues); }
            updates.Add(part, xml);
        }
        var notes = new List<string>();
        if (removed.Count > 0) notes.Add("Миниатюры и дополнительные свойства Word удалены.");
        if (links > 0) notes.Add($"Внешние адреса Word заменены безопасным адресом ({links}).");
        return new(package.Save(updates, redactor, removed), issues.ToArray(), notes);
    }

    private static void CleanWord(XElement root, Redactor redactor, ISet<string> issues)
    {
        var elements = root.DescendantsAndSelf().ToArray();
        if (elements.Any(e => e.Name.LocalName is "object" or "altChunk" or "control" or "subDoc"))
            throw new ProcessingException("Word содержит неподдерживаемый встроенный объект.");
        foreach (var binding in elements.Where(e => e.Name.LocalName == "dataBinding")) binding.Remove();

        string partLocation = redactor.Location; int paragraphIndex = 0;
        using (redactor.BeginFragmentScope(paragraph: true))
        foreach (var paragraph in elements.Where(e => e.Name.LocalName == "p")) {
            redactor.Location = partLocation + " · абзац " + (++paragraphIndex);
            WordRuns(paragraph, nodes => ChangeRuns(nodes, redactor));
        }
        redactor.Location = partLocation + " · служебные элементы";
        foreach (var element in elements)
        {
            var name = element.Name.LocalName;
            if (name is "drawing" or "pict") issues.Add("Графические элементы Word требуют ручной проверки.");
            if (name is "instrText" or "delInstrText")
            {
                issues.Add("Коды полей Word оставлены без изменений и могут содержать конфиденциальные сведения; требуется ручная проверка.");
            }
            else if (name is not ("t" or "delText") || !element.Ancestors().Any(e => e.Name.LocalName == "p"))
            {
                foreach (var text in element.Nodes().OfType<XText>())
                    if (redactor.HasMatch(text.Value)) text.Value = redactor.Transform(text.Value);
            }
            foreach (var attr in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
            {
                var attrName = attr.Name.LocalName;
                if (name == "compatSetting" && attrName == "uri" && attr.Value == "http://schemas.microsoft.com/office/word") continue;
                if (attrName is "author" or "initials") attr.Value = redactor.Transform(attr.Value, "organization");
                else if (attrName is "descr" or "title" or "tooltip") attr.Value = redactor.Transform(attr.Value);
                else if (redactor.HasMatch(attr.Value)) issues.Add("Атрибут Word с совпадением оставлен без изменений.");
            }
        }
        if (root.Document?.DescendantNodes().OfType<XComment>().Any(c => redactor.HasMatch(c.Value)) == true)
            issues.Add("Комментарий XML с совпадением оставлен без изменений.");
    }

    private static void WordRuns(XElement paragraph, Action<XElement[]> visit)
    {
        var runs = new List<XElement>();
        void Flush()
        {
            if (runs.Count == 0) return;
            visit(runs.ToArray());
            runs.Clear();
        }
        void Collect(XElement parent)
        {
            foreach (var item in parent.Elements())
            {
                if (item.Name.LocalName is "t" or "delText") runs.Add(item);
                else if (item.Name.LocalName is "br" or "cr" or "tab" or "p" or "fldChar" or "instrText" or "drawing" or "pict") Flush();
                else Collect(item);
            }
        }
        Collect(paragraph);
        Flush();
    }

    internal static byte[] Restore(byte[] input, bool word, LabelRestorer restorer)
    {
        using var package = new Package(input);
        var main = word ? "word/document.xml" : "xl/workbook.xml";
        if (!package.Has(main) || !package.Has("[Content_Types].xml") || !package.Has("_rels/.rels"))
            throw new ProcessingException("В документе отсутствуют обязательные части Office.");
        var parts = word ? WordParts : ExcelParts;
        var updates = new Dictionary<string, XDocument>();
        foreach (var part in package.Parts)
        {
            restorer.Control?.Check();
            if (!parts.IsMatch(part) || part.EndsWith(".rels", StringComparison.Ordinal) || part == "[Content_Types].xml") continue;
            var xml = package.Xml(part);
            var root = xml.Root ?? throw new ProcessingException("В документе есть пустая часть XML.");
            if (part == main && root.Name.LocalName != (word ? "document" : "workbook"))
                throw new ProcessingException("Некорректная структура документа Office.");
            var before = restorer.Replaced;
            if (part.StartsWith("docProps/", StringComparison.Ordinal))
            {
                foreach (var property in root.Elements().Where(e => !e.HasElements))
                {
                    var value = restorer.Text(property.Value);
                    if (value != property.Value) property.Value = value;
                }
            }
            else if (word)
            {
                foreach (var element in root.DescendantsAndSelf())
                {
                    var name = element.Name.LocalName;
                    if (name == "p") WordRuns(element, nodes => ApplyRuns(nodes, restorer.Edits(string.Concat(nodes.Select(n => n.Value)))));
                    if (name is not ("instrText" or "delInstrText") &&
                        (name is not ("t" or "delText") || !element.Ancestors().Any(e => e.Name.LocalName == "p")))
                    {
                        foreach (var node in element.Nodes().OfType<XText>())
                            node.Value = restorer.Text(node.Value);
                    }
                    foreach (var attr in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
                        if (attr.Name.LocalName is "author" or "initials" or "descr" or "title" or "tooltip")
                            attr.Value = restorer.Text(attr.Value);
                }
            }
            else if (part == "xl/sharedStrings.xml")
            {
                foreach (var item in root.Named("si")) RestoreCellRuns(item, restorer);
            }
            else if (root.Name.LocalName == "worksheet")
            {
                foreach (var cell in root.Named("sheetData").SelectMany(data => data.Named("row"))
                                         .SelectMany(row => row.Named("c")).Where(cell => !cell.Named("f").Any()))
                {
                    if (cell.Attr("t") == "inlineStr" && cell.Named("is").FirstOrDefault() is { } inline) {
                        string joined=string.Concat(CellRuns(inline).Select(n=>n.Value));
                        if(restorer.OriginalType(joined)=="number") {string restored=restorer.Text(joined);if(restored!=joined&&FormatShapes.JsonNumber(restored)){inline.ReplaceWith(new XElement(cell.Name.Namespace+"v",restored));cell.SetAttributeValue("t","n");}}
                        else RestoreCellRuns(inline,restorer);
                    } else if (cell.Named("v").FirstOrDefault() is { } value && cell.Attr("t") is null or "n" or "str") {
                        string beforeValue=value.Value;string restored=restorer.Text(beforeValue);if(restored!=beforeValue){value.Value=restored;if(restorer.OriginalType(beforeValue)=="number")cell.SetAttributeValue("t","n");else cell.SetAttributeValue("t","str");}
                    }
                }
            }
            if (restorer.Replaced > before) updates.Add(part, xml);
        }
        return updates.Count == 0 ? [] : package.Save(updates);
    }

    private static void RestoreCellRuns(XElement item, LabelRestorer restorer)
    {
        var runs = CellRuns(item);
        var joined = string.Concat(runs.Select(n => n.Value));
        // Excel interprets literal _xHHHH_ sequences in string values.
        var edits = restorer.Edits(joined).Select(edit => edit with
        {
            Replacement = ExcelEscape.Replace(edit.Replacement, match => "_x005F_" + match.Value[1..])
        }).ToList();
        ApplyRuns(runs, edits);
    }

    public static FileResult Workbook(byte[] input, Redactor redactor, bool header)
    {
        redactor.Context = ReadContext(input, false, redactor.Control);
        using var package = new Package(input);
        var documents = package.Parts.Where(part => ExcelParts.IsMatch(part)).ToDictionary(part => part, package.Xml);
        XElement Get(string part, string name) =>
            documents.TryGetValue(part, out var doc) && doc.Root?.Name.LocalName == name ? doc.Root :
                throw new ProcessingException("Некорректная структура книги XLSX.");
        var book = Get("xl/workbook.xml", "workbook");
        var relations = Get("xl/_rels/workbook.xml.rels", "Relationships").Named("Relationship").ToArray();
        _ = Get("[Content_Types].xml", "Types");
        _ = Get("_rels/.rels", "Relationships");
        var report = new WorkbookReport();
        var extra = package.Parts.Count(p => !documents.ContainsKey(p));
        if (extra > 0) report.Add(null, null, $"оставлены дополнительные части книги ({extra})");
        if (relations.Any(r => string.Equals(r.Attr("TargetMode"), "external", StringComparison.OrdinalIgnoreCase)))
            report.Add(null, null, "внешняя связь книги оставлена без изменений");

        var strings = documents.TryGetValue("xl/sharedStrings.xml", out var shared) ?
            shared.Root?.Named("si").ToArray() ?? [] : [];
        var sharedFields = new Dictionary<int, string>();
        var sharedFragments = new Dictionary<int, (string Kind, FragmentTag Tag)>();
        var escapedUses = new HashSet<int>();
        var sharedLocations = new Dictionary<int, List<string>>();
        var unclassifiedSharedUses = new HashSet<int>();
        var sheets = new Dictionary<string, int>();
        int sheetNo = 0;
        foreach (var sheet in book.Named("sheets").SelectMany(s => s.Named("sheet")))
        {
            redactor.Control?.Check();
            int number = ++sheetNo;
            var link = relations.FirstOrDefault(r => r.Attr("Id") == sheet.LinkId());
            if (link?.Attr("Target") is not { } target || Resolve("xl/workbook.xml", target) is not { } path || !package.Has(path))
                throw new ProcessingException("Некорректная ссылка на лист XLSX.");
            if (!documents.TryGetValue(path, out var document) || document.Root?.Name.LocalName != "worksheet")
            {
                report.Add(number, null, "неподдерживаемый тип листа");
                continue;
            }
            if (!sheets.TryAdd(path, number)) throw new ProcessingException("Некорректная ссылка на лист XLSX.");
            var root = document.Root;
            SheetLinks(package, root, path, number, report);
            var headings = new Dictionary<string, string>();
            bool first = true;
            var rowScope = new FragmentSession(redactor.Fragments);
            foreach (var row in root.Named("sheetData").SelectMany(s => s.Named("row")))
            {
                string CellText(XElement c) {
                    if (c.Attr("t") == "s" && int.TryParse(c.Named("v").FirstOrDefault()?.Value, out int si) && si >= 0 && si < strings.Length) return string.Concat(CellRuns(strings[si]).Select(t => t.Value));
                    if (c.Named("is").FirstOrDefault() is { } inline) return string.Concat(CellRuns(inline).Select(t => t.Value));
                    return c.Named("v").FirstOrDefault()?.Value ?? "";
                }
                string rowText = string.Join("\t", row.Named("c").Select(CellText));
                var rowScan = rowScope.Preview(rowText); rowScope.Commit(rowScan);
                foreach (var issue in rowScan.Issues) redactor.Audit.AddUnverified(issue);
                var rowFragment = rowScan.Regions.FirstOrDefault(); bool rowStartRecorded = false;
                if (rowFragment is not null) report.Add(number, row.Attr("r"), "строка скрыта целиком по шаблону конфиденциального фрагмента; проверьте границы и неподдержанные элементы");
                foreach (var cell in row.Named("c"))
                {
                    var reference = cell.Attr("r");
                    var address = CellRef.Match(reference ?? "");
                    if (!address.Success || cell.Elements().Any(e => e.Name.LocalName is not ("f" or "v" or "is" or "extLst")))
                    {
                        report.Add(number, reference ?? row.Attr("r"), "неподдерживаемая ячейка");
                        continue;
                    }
                    redactor.Location = $"XLSX · лист {number}, ячейка {reference}";
                    var column = address.Groups[1].Value;
                    var type = cell.Attr("t") ?? "n";
                    var value = cell.Named("v").FirstOrDefault();
                    var container = cell.Named("is").FirstOrDefault();
                    int index = -1;
                    if (type == "s")
                    {
                        if (!int.TryParse(value?.Value, out index) || index < 0 || index >= strings.Length)
                        {
                            report.Add(number, reference, "неизвестный индекс общей строки");
                            continue;
                        }
                        container = strings[index];
                    }
                    if (first && header && container is not null)
                    {
                        var heading = string.Concat(CellRuns(container).Select(t => t.Value));
                        if (redactor.IsSensitiveField(heading) || PolicyCatalog.Hint(heading) is not null) headings[column] = heading;
                    }
                    var field = first && header ? null : headings.GetValueOrDefault(column);
                    if (cell.Named("f").FirstOrDefault() is { } formula)
                    {
                        if (rowFragment is not null || field is not null || FormulaUnsafe(formula, redactor))
                            report.Add(number, formula.Attr("ref") ?? reference, "формула оставлена без изменений");
                        else value?.Remove();
                    }
                    else if (container is not null)
                    {
                        var nodes = CellRuns(container);
                        if (nodes.Any(n => ExcelEscape.IsMatch(n.Value)))
                        {
                            if (index >= 0) escapedUses.Add(index);
                            report.Add(number, reference, "специальное кодирование Excel");
                        }
                        else if (index < 0) { ChangeRuns(nodes, redactor, field, rowFragment?.Kind, rowFragment is null ? null : rowFragment.Tag with { Start = rowFragment.Tag.Start && !rowStartRecorded }); if (rowFragment is not null && nodes.Length > 0) rowStartRecorded = true; }
                        else {
                            if (rowFragment is not null) {
                                bool previousStart = sharedFragments.TryGetValue(index, out var priorFragment) && priorFragment.Tag.Start;
                                sharedFragments[index] = (rowFragment.Kind, rowFragment.Tag with { Start = previousStart || rowFragment.Tag.Start && !rowStartRecorded }); rowStartRecorded = true;
                                report.Add(number, reference, "общая строка из конфиденциального блока скрыта во всех ее использованиях");
                            }
                            if (!sharedLocations.TryGetValue(index, out var places)) sharedLocations[index] = places = [];
                            if (places.Count < 50) places.Add(redactor.Location);
                            if (redactor.IsSensitiveField(field)) {
                                if (unclassifiedSharedUses.Contains(index)) report.Add(number, reference, "общая строка используется также вне чувствительного поля; строгое правило применено ко всем ее использованиям");
                                if (sharedFields.TryGetValue(index, out var previous) && SensitiveNumbers.NormalizeField(previous) != SensitiveNumbers.NormalizeField(field!)) {
                                    sharedFields[index] = redactor.StrictField(previous, field!);
                                    report.Add(number, reference, "общая строка используется в полях разных типов; применено наиболее строгое правило ко всем ее использованиям");
                                } else sharedFields[index] = field!;
                            } else {
                                unclassifiedSharedUses.Add(index);
                                if (sharedFields.ContainsKey(index)) report.Add(number, reference, "общая строка используется также вне чувствительного поля; строгое правило применено ко всем ее использованиям");
                            }
                            if (PolicyCatalog.Hint(field) is not null) redactor.Audit.ObserveField(redactor.CreatePlan(string.Concat(nodes.Select(n => n.Value)), field));
                        }
                    }
                    else if (value is not null)
                    {
                        if (type is not ("n" or "str" or "b" or "e" or "d") || ExcelEscape.IsMatch(value.Value))
                        {
                            report.Add(number, reference, "неподдерживаемое значение ячейки");
                            continue;
                        }
                        redactor.ValueType = type == "n" ? "number" : type == "b" ? "boolean" : "string";
                        string clean;
                        try { clean = redactor.Transform(value.Value, field, forcedFragment: rowFragment?.Kind, forcedTag: rowFragment is null ? null : rowFragment.Tag with { Start = rowFragment.Tag.Start && !rowStartRecorded }); } finally { redactor.ValueType = "string"; }
                        if (redactor.TryShape(clean, out var alias) && alias.Type == "number" && FormatShapes.JsonNumber(alias.Value)) { value.Value = alias.Value; continue; }
                        if (rowFragment is not null && !string.IsNullOrWhiteSpace(value.Value)) rowStartRecorded = true;
                        if (clean == value.Value) continue;
                        redactor.Transform(clean, field, true);
                        value.ReplaceWith(new XElement(cell.Name.Namespace + "is", new XElement(cell.Name.Namespace + "t", clean)));
                        cell.SetAttributeValue("t", "inlineStr");
                    }
                }
                first = false;
            }
            if (rowScope.Finish() is { } openIssue) redactor.Audit.AddUnverified(openIssue);
        }
        if (sheetNo == 0) throw new ProcessingException("В книге отсутствуют листы.");
        for (int i = 0; i < strings.Length; i++)
        {
            redactor.Location = sharedLocations.TryGetValue(i, out var places) ? string.Join("; ", places) : $"XLSX · общая строка {i + 1}";
            var nodes = CellRuns(strings[i]);
            if (nodes.Any(n => ExcelEscape.IsMatch(n.Value)))
            {
                if (!escapedUses.Contains(i)) report.Add(null, null, "специальное кодирование в общих строках");
            }
            else { var f = sharedFragments.GetValueOrDefault(i); ChangeRuns(nodes, redactor, sharedFields.GetValueOrDefault(i), f.Kind, f.Tag); }
        }

        if (report.IsEmpty) book.Named("calcPr").FirstOrDefault()?.SetAttributeValue("fullCalcOnLoad", "1");
        foreach (var (part, document) in documents)
        {
            var root = document.Root ?? throw new ProcessingException("В книге есть пустая часть XML.");
            if (part.StartsWith("docProps/")) { redactor.Location = "XLSX · свойства"; CleanProperties(root, redactor); }
            if (part is "[Content_Types].xml" or "_rels/.rels" or "xl/_rels/workbook.xml.rels") continue;
            ScanWorkbook(root, sheets.TryGetValue(part, out int number) ? number : null, null, redactor, report);
        }
        return new(package.Save(documents, redactor), report.Lines());
    }

    private static XElement[] CellRuns(XElement container) =>
        container.Elements().SelectMany(e => e.Name.LocalName switch
        {
            "t" => new[] { e },
            "r" => e.Named("t"),
            _ => []
        }).ToArray();

    private static bool FormulaUnsafe(XElement element, Redactor redactor) =>
        ExternalFormula.IsMatch(element.Value) || redactor.HasMatch(element.Value) || ExcelEscape.IsMatch(element.Value);

    private static void ScanWorkbook(XElement node, int? sheet, string? reference, Redactor redactor, WorkbookReport report)
    {
        var name = node.Name.LocalName;
        if (name is "c" or "row") reference = node.Attr("r") ?? reference;
        var address = node.Attr("ref") ?? node.Attr("sqref") ?? reference;
        if (ExtraElements.Contains(name))
        {
            if (name is not ("drawing" or "legacyDrawing" or "legacyDrawingHF"))
                report.Add(sheet, address, name == "hyperlink" ? "ссылка оставлена без изменений" : "неподдерживаемый элемент");
            return;
        }
        if (name is "f" or "definedName" or "formula" or "formula1" or "formula2" && FormulaUnsafe(node, redactor))
        {
            report.Add(sheet, address, "формула оставлена без изменений");
            return;
        }
        if (node.Attributes().Any(a => !a.IsNamespaceDeclaration && redactor.HasMatch(a.Value)) ||
            node.Nodes().OfType<XText>().Any(t => !redactor.KnownShape(t.Value) && redactor.HasMatch(t.Value)))
            report.Add(sheet, reference, "остаточные данные в неизменяемом элементе");
        foreach (var child in node.Elements()) ScanWorkbook(child, sheet, reference, redactor, report);
    }

    private static void SheetLinks(Package package, XElement root, string path, int sheet, WorkbookReport report)
    {
        var separator = path.LastIndexOf('/');
        var rels = path[..(separator + 1)] + "_rels/" + path[(separator + 1)..] + ".rels";
        if (!package.Has(rels))
        {
            if (root.Elements().Any(e => e.Name.LocalName is "drawing" or "legacyDrawing"))
                report.Add(sheet, null, "неподдерживаемый объект листа");
            return;
        }
        var links = package.Xml(rels).Root?.Named("Relationship") ?? [];
        foreach (var relation in links)
        {
            var type = relation.Attr("Type")?.Split('/').Last();
            if (type == "hyperlink")
            {
                var refs = root.Named("hyperlinks").SelectMany(e => e.Named("hyperlink"))
                    .Where(e => e.LinkId() == relation.Attr("Id")).Select(e => e.Attr("ref")).DefaultIfEmpty();
                foreach (var reference in refs) report.Add(sheet, reference, "внешняя ссылка оставлена без изменений");
                continue;
            }
            if (type is "comments" or "drawing" or "table" && relation.Attr("Target") is { } target &&
                Resolve(path, target) is { } part && package.Has(part))
            {
                XElement? extra;
                try { extra = package.Xml(part).Root; }
                catch (ProcessingException) { extra = null; }
                if (extra is null)
                {
                    report.Add(sheet, null, "неподдерживаемый объект листа");
                    continue;
                }
                if (type == "comments")
                    foreach (var item in extra.Named("commentList").SelectMany(e => e.Named("comment")))
                        report.Add(sheet, item.Attr("ref"), "комментарий оставлен без изменений");
                else if (type == "table") report.Add(sheet, extra.Attr("ref"), "дополнительные свойства таблицы");
                else foreach (var anchor in extra.Elements())
                {
                    static int? Row(XElement node, string side) =>
                        int.TryParse(node.Named(side).FirstOrDefault()?.Named("row").FirstOrDefault()?.Value, out int index)
                        && index is >= 0 and < 1048576 ? index + 1 : null;
                    var start = Row(anchor, "from");
                    var end = Row(anchor, "to") ?? start;
                    report.Add(sheet, start is null ? null : $"{start}:{end}", "вложенный рисунок или объект оставлен без изменений");
                }
            }
            else report.Add(sheet, null, "неподдерживаемая связь или вложение оставлены без изменений");
        }
    }

    private sealed class WorkbookReport
    {
        private readonly SortedDictionary<string, SortedSet<string>> items = new(StringComparer.Ordinal);
        public bool IsEmpty => items.Count == 0;

        public void Add(int? sheet, string? reference, string reason)
        {
            string key = (sheet is null ? "книга" : $"лист №{sheet}") + " — " + reason;
            if (!items.TryGetValue(key, out var positions)) items[key] = positions = new(StringComparer.Ordinal);
            if (reference is null) { positions.Add(""); return; }
            foreach (var address in reference.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var groups = address.Replace("$", "").Split(':').Select(value => RowRef.Match(value)).ToArray();
                if (groups.Length is < 1 or > 2 || groups.Any(g => !g.Success)) positions.Add("");
                else
                {
                    string first = groups[0].Groups[1].Value, last = groups[^1].Groups[1].Value;
                    positions.Add(first == last ? first : $"{first}–{last}");
                }
            }
            if (positions.Count == 0) positions.Add("");
        }

        public string[] Lines() => items.Select(kv =>
        {
            var rows = kv.Value.Where(v => v.Length > 0).OrderBy(v => int.Parse(v.Split('–')[0])).ToArray();
            var position = rows.Length > 0 ? ", строки " + string.Join(", ", rows) : "";
            var unknown = kv.Value.Contains("") ? (rows.Length == 0 ? ", без привязки к строке" : "; часть без привязки к строке") : "";
            return kv.Key + position + unknown + ".";
        }).ToArray();
    }
}

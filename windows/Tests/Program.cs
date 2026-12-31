using LocalRedact;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

var root = Path.GetFullPath(args[0]);
Directory.CreateDirectory(root); AppStorage.TestRoot = Path.Combine(root, "profile");
string fixtures = SyntheticFixtures.Create(root);
string target = Directory.CreateDirectory(Path.Combine(root, "results")).FullName;
const string password = "Windows port password";
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
void Fail(Action action, string message) { try { action(); } catch (ProcessingException) { return; } throw new Exception(message); }
void Pass(string message) => Console.WriteLine("PASS " + message);
string Masked(BatchResult batch, string extension) => Path.Combine(batch.Directory, "file-0001" + extension);
if (!args.Contains("--invalid-package")) ClassifierTests.Run();
if (args.Contains("--opencode-only")) { await OpenCodeTests.Run(root); return; }
if (args.Contains("--stage5-only")) { StageFiveTests.Run(root, target); return; }
if (args.Contains("--stage4-only")) { StageFourTests.Run(root, target); return; }
if (args.Contains("--stage3-only")) { StageThreeTests.Run(root, target); return; }
if (args.Contains("--stage2-only")) { StageTwoTests.Run(root, target); return; }
if (args.Contains("--policy-only")) { PolicyTests.Run(root, target); return; }
if (args.Contains("--pdf-only")) { VerifyPdf(); return; }

if (args.Contains("--package-only"))
{
    RulePackageTests.Run(root, args.Skip(2).ToArray());
    return;
}
if (args.Contains("--invalid-package"))
{
    try { _ = RulePackage.Status; _ = PolicyCatalog.Document; } catch { Pass("Invalid package stopped startup"); return; }
    throw new Exception("Invalid package accepted");
}

var priorCases = JsonSerializer.Deserialize<string[][]>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "detectors.json")))!;
foreach (var pair in priorCases) { string actual = new Redactor([]).Text(pair[0]); Check(actual == pair[1], "Detector regression: " + pair[0] + "\nactual: " + actual + "\nexpected: " + pair[1]); }
foreach (var (value, kind) in new[] { ("7707083893", "INN"), ("500100732259", "INN"), ("112-233-445 95", "SNILS"), ("4111 1111 1111 1111", "CARD"), ("Паспорт серия 45 01 номер 123456", "PASSPORT"), ("Р/с 40702810900000002851 БИК 044525225", "BANKACCOUNT") })
    Check(Review.TextFindings(value, []).Single(f => f.Kind == kind).Kind == kind, "Numeric kind: " + value);
foreach (var value in new[] { "7707083894", "500100732258", "112-233-445 96", "4111 1111 1111 1112", "123456789012", "2026-11-19" })
    Check(Review.TextFindings(value, []).Count == 0, "False numeric match: " + value);
Check(Review.TextFindings("ИНН: 7707083894", []).Single().Reason.Contains("не совпадают"), "Contextual invalid INN");
Check(Review.TextFindings("Р/с 40702810900000002851 БИК 044525225", []).Single(f => f.Kind == "BANKACCOUNT").Reason.Contains("не совпадает"), "Account BIK explanation");
string person = "Иванов Иван Иванович\nИванову Ивану Ивановичу\nИ. И. Иванов\nООО «Маяк-Тест»\nООО \"Маяк-Тест\"";
var personFindings = Review.TextFindings(person, []);
var personMasked = Review.SelectedText(person, personFindings, new HashSet<int>()).Text;
Check(personMasked.Contains("<NAME_1_V2>") && personMasked.Contains("<NAME_1_V3>") && personMasked.Contains("<ORG_1_V2>"), "Variant labels: " + personMasked + "\n" + string.Join("\n", personFindings.Select(f=>f.Value+" => "+f.Entity)));
Check(Review.TextFindings("Иванов Иван; И. Иванов; Иванов Игорь", []).Any(f => f.Reason.Contains("Неоднозначное")), "Initial ambiguity");
var perOccurrence = Review.TextFindings("a@synthetic.invalid a@synthetic.invalid", []);
Check(Review.SelectedText("a@synthetic.invalid a@synthetic.invalid", perOccurrence, new HashSet<int> { 0 }).Text == "a@synthetic.invalid <EMAIL_1>", "Individual text override");
Pass($"{priorCases.Length} earlier detectors, checksums, initials, declensions and individual overrides");

// Persistent library, atomic failure, enabled dictionaries and corrupted-store preservation.
var library = new DictionaryLibrary(); library.SaveDraft("draft-secret");
string id1 = library.Save(null, "First", ["internal-alpha"]), id2 = library.Save(null, "Second", ["internal-beta"]);
library.SetEnabled(id2, false);
var reopened = new DictionaryLibrary();
Check(reopened.Draft == "draft-secret" && reopened.Effective().SequenceEqual(new[] { "draft-secret", "internal-alpha" }), "Persisted library");
reopened.Save(id1, "Renamed", ["internal-gamma"]); reopened.Delete(id2);
Check(new DictionaryLibrary().Dictionaries.Single().Name == "Renamed", "Edit/delete dictionaries");
Fail(() => reopened.Save(null, "Too large", Enumerable.Range(0, 501).Select(i => "secret-" + i)), "Library limit");
Check(new DictionaryLibrary().Dictionaries.Count == 1, "Failed write preserves library");
string libraryPath = Path.Combine(AppStorage.Root, "Dictionaries-v1.json");
File.WriteAllText(libraryPath, "broken"); var corrupt = new DictionaryLibrary();
Fail(() => corrupt.SaveDraft("replacement"), "Corrupted library overwritten"); Check(File.ReadAllText(libraryPath) == "broken", "Corruption protection");
Pass("dictionary persistence, enabled sets, edits, limits and corruption protection");

SyntheticFixtures.Legacy(fixtures,"synthetic-only-password");
bool legacyVerified = false;
Directory.CreateDirectory(RestoreStore.DirectoryPath);
foreach (string legacy in Directory.EnumerateFiles(Path.Combine(fixtures, "Legacy"), "*.map"))
{
    string id = Path.GetFileNameWithoutExtension(legacy);
    File.Copy(legacy, Path.Combine(RestoreStore.DirectoryPath, Path.GetFileName(legacy)), true);
    RestoreArchive archive;
    try { archive = RestoreStore.LoadArchive(id, "synthetic-only-password"); } catch (ProcessingException) { continue; }
    if (archive.Files.Count != 0 || archive.Originals.Count == 0) continue;
    var value = archive.Originals.First();
    string source = Path.Combine(root, "legacy.txt"); File.WriteAllText(source, $"Edited <{value.Key}_{id}>");
    var audit = RestoreInspection.Inspect(source, ',', "synthetic-only-password");
    Check(audit.LegacyMap && audit.MayRestore && audit.Missing.Length == 0, "Legacy map audit");
    var restored = Restore.File(source, target, ',', "synthetic-only-password", audit.Fingerprint);
    Check(File.ReadAllText(restored.Path) == "Edited " + value.Value, "Legacy map exact restoration"); legacyVerified = true; break;
}
Check(legacyVerified, "No archived legacy map reopened");
Pass("synthetic legacy encrypted map and exact restoration");

// Streamed exact byte restoration in all supported text encodings, across byte-buffer boundaries.
string csvText = "company;email;note\r\n\"ООО \"\"Маяк-Тест\"\"\";qa@synthetic.invalid;\"" + new string('x', 65520) + "🙂\r\n\"\"quoted\"\"\"\r\nООО «Пример-Тест»;qa@synthetic.invalid;end\r\n";
var encodings = new (Encoding Encoding, byte[] Prefix)[] { (new UTF8Encoding(false, true), []), (new UTF8Encoding(false, true), [0xef,0xbb,0xbf]), (new UnicodeEncoding(false,false,true), [0xff,0xfe]), (new UnicodeEncoding(true,false,true), [0xfe,0xff]) };
foreach (var (encoding, prefix) in encodings)
{
    string source = Path.Combine(root, "source.csv"); byte[] bytes = prefix.Concat(encoding.GetBytes(csvText)).ToArray(); File.WriteAllBytes(source, bytes);
    var batch = Batch.Run([source], target, new([], ';', true, password)); var output = Masked(batch, ".csv");
    var audit = RestoreInspection.Inspect(output, ';', password);
    Check(audit.Known == 4 && audit.Missing.Length == 0 && audit.MayRestore, "CSV audit");
    var restored = Restore.File(output, target, ';', password, audit.Fingerprint);
    Check(File.ReadAllBytes(restored.Path).SequenceEqual(bytes), "CSV exact bytes");
    var endings = new[] { "\n", "\r", "\r\n", "\v", "\f", "\u0085", "\u2028", "\u2029" };
    var expected = endings.Select(e => "🙂" + e).Append("last").ToArray();
    string unicode = Path.Combine(root, "unicode.log"); File.WriteAllBytes(unicode, prefix.Concat(encoding.GetBytes(string.Concat(expected))).ToArray());
    var records = new List<string>(); Streaming.Records(unicode, false, null, "", (v, _) => records.Add(v));
    Check(records.SequenceEqual(expected), "Unicode line separators");
}
Pass("UTF-8, BOM, UTF-16 LE/BE, Unicode endings, multiline CSV and exact byte restoration");

string textPath = Path.Combine(root, "source.txt");
string text = person + "\nContact qa@synthetic.invalid\nAgain qa@synthetic.invalid\n";
File.WriteAllText(textPath, text, new UTF8Encoding(false));
var textBatch = Batch.Run([textPath], target, new([], ',', false, password)); string maskedText = Masked(textBatch, ".txt");
var fresh = RestoreInspection.Inspect(maskedText, ',', password);
Check(fresh.Known == 7 && fresh.Missing.Length == 0, "Fresh text audit");
var restoredText = Restore.File(maskedText, target, ',', password, fresh.Fingerprint);
Check(File.ReadAllText(restoredText.Path) == text, "Exact variant restoration");
string returned = Path.Combine(root, "returned.txt"); var maskedLines = File.ReadAllText(maskedText).Split('\n');
File.WriteAllText(returned, maskedLines[0] + "\n" + maskedLines[5] + $"\n<EMAIL_99_{fresh.BatchId}>\n<EMAIL_1_{fresh.BatchId[..31]}X>");
var changed = RestoreInspection.Inspect(returned, ',', password);
Check(changed.Known == 2 && changed.Unknown.Length == 1 && changed.Damaged.Length == 1 && changed.Missing.Sum(m => m.Count) == 5, "Changed marker audit");
File.WriteAllText(returned, "All labels removed");
Check(RestoreInspection.Inspect(returned, ',', password, fresh.BatchId).Missing.Sum(m => m.Count) == 7, "All labels removed");
int resultCount = Directory.GetDirectories(target).Length;
Fail(() => Restore.File(returned, target, ',', password, fresh.Fingerprint), "Changed source accepted");
Check(Directory.GetDirectories(target).Length == resultCount, "Changed source leaves no result");
Fail(() => Restore.File(maskedText, target, ',', "wrong password"), "Wrong password");
string mapPath = Path.Combine(RestoreStore.DirectoryPath, fresh.BatchId + ".map");
var mapBytes = File.ReadAllBytes(mapPath); mapBytes[^1] ^= 1; File.WriteAllBytes(mapPath, mapBytes);
Fail(() => Restore.File(maskedText, target, ',', password), "Tampered map"); mapBytes[^1] ^= 1; File.WriteAllBytes(mapPath, mapBytes);
var multi = Batch.Run([textPath, textPath.Replace("source", "other")], target, new([], ',', false, password)); // Missing second file is reported.
File.WriteAllText(Path.Combine(root, "second.txt"), text);
var ambiguousBatch = Batch.Run([textPath, Path.Combine(root,"second.txt")], target, new([], ',', false, password));
var ambiguous = RestoreInspection.Inspect(Masked(ambiguousBatch,".txt"), ',', password);
Check(ambiguous.BaselineRequired && !ambiguous.MayRestore, "Ambiguous source selection");
Check(RestoreInspection.Inspect(Masked(ambiguousBatch,".txt"), ',', password, ambiguous.BatchId, "file-0001.txt").MayRestore, "Explicit source selection");
Pass("missing/damaged/unknown markers, count history, stale audit, password, map authentication and ambiguous sources");

// File review decisions, added rules and stale-source refusal.
string reviewPath = Path.Combine(root,"review.txt"); File.WriteAllText(reviewPath,"keep@synthetic.invalid unknown-project");
var review = Review.File(reviewPath,new([],Header:false),["unknown-project"]);
Check(review.Findings.Count == 2 && review.Findings.Any(f=>f.Kind=="CUSTOM"), "File manual rule");
var decisions = new Dictionary<string,FileReviewDecision> { [reviewPath] = new(review.Fingerprint, new(StringComparer.Ordinal) { "keep@synthetic.invalid" }, ["unknown-project"]) };
var reviewed = Batch.Run([reviewPath], target, new([],Header:false,Reviews:decisions));
Check(File.ReadAllText(Masked(reviewed,".txt")) == "keep@synthetic.invalid <CUSTOM_1>", "File review decisions");
File.AppendAllText(reviewPath," changed"); var refused = Batch.Run([reviewPath],target,new([],Header:false,Reviews:decisions));
Check(!File.Exists(Masked(refused,".txt")) && refused.Report.Contains("изменился после просмотра"), "Stale review");
Pass("manual file rules, exclusions, immutable decisions and stale-source refusal");

// DOCX and XLSX use identical entity contexts and inspect labels split across runs.
foreach (string ext in new[] { ".docx", ".xlsx" })
{
    string source = Path.Combine(root, "entities" + ext); File.Copy(Path.Combine(fixtures, ext == ".docx" ? "doc.docx" : "book.xlsx"), source, true);
    string part = ext == ".docx" ? "word/document.xml" : "xl/worksheets/sheet1.xml";
    string[] values = ["Иванов Иван Иванович", "Иванову Ивану Ивановичу", "И. И. Иванов", "ООО «Маяк-Тест»", "АО «Пример-Тест»", "qa@synthetic.invalid"];
    string document = ext == ".docx" ? "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" + string.Concat(values.Select(v=>"<w:p><w:r><w:t>"+v+"</w:t></w:r></w:p>")) + "</w:body></w:document>" :
        "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>" + string.Concat(values.Select((v,i)=>$"<row r=\"{i+1}\"><c r=\"A{i+1}\" t=\"inlineStr\"><is><t>{v}</t></is></c></row>")) + "</sheetData></worksheet>";
    using (var package = ZipFile.Open(source, ZipArchiveMode.Update)) { package.GetEntry(part)!.Delete(); using var stream=package.CreateEntry(part).Open(); stream.Write(Encoding.UTF8.GetBytes(document)); }
    var preview = Review.File(source,new([],Header:false)); var names=preview.Findings.Where(f=>f.Kind=="NAME").ToArray();
    Check(preview.PolicyReport!.Files[0].Categories.Any(c => c.Locations.Any(l => l.StartsWith(ext == ".docx" ? "Word ·" : "XLSX ·"))), "Office policy locations");
    Check(names.Length==3 && names.Select(n=>n.Entity).Distinct().Count()==1,"Office context: "+ext);
    var batch=Batch.Run([source],target,new([],Header:false,RestorePassword:password)); string output=Masked(batch,ext);
    var audit=RestoreInspection.Inspect(output,',',password); Check(audit.Missing.Length==0 && audit.Known>=6,"Office audit: "+ext);
    // Simulate external AI splitting the first marker at a formatting boundary.
    using(var package=ZipFile.Open(output,ZipArchiveMode.Update)) {
        var entry=package.GetEntry(part)!; XDocument xml; using(var stream=entry.Open()) xml=XDocument.Load(stream);
        var node=xml.Descendants().First(e=>e.Name.LocalName=="t" && e.Value.Contains("<NAME_"));
        string value=node.Value;
        if (ext == ".xlsx" && node.Parent!.Name.LocalName == "is")
            node.ReplaceWith(new XElement(node.Name.Namespace + "r",new XElement(node.Name,value[..10])),new XElement(node.Name.Namespace + "r",new XElement(node.Name,value[10..])));
        else { node.Value=value[..10]; node.Parent!.AddAfterSelf(new XElement(node.Parent.Name,new XElement(node.Name,value[10..]))); }
        entry.Delete(); using var streamOut=package.CreateEntry(part).Open(); xml.Save(streamOut);
    }
    var splitAudit=RestoreInspection.Inspect(output,',',password); Check(splitAudit.Missing.Length==0 && splitAudit.Known==audit.Known,"Split marker audit: " + ext + $" expected {audit.Known}, actual {splitAudit.Known}");
    var back=Restore.File(output,target,',',password,splitAudit.Fingerprint);
    using var archive=ZipFile.OpenRead(back.Path); using var xmlStream=archive.GetEntry(part)!.Open(); var restored=XDocument.Load(xmlStream);
    Check(values.All(v=>restored.Root!.Value.Contains(v)),"Office restoration: "+ext);
}
Pass("DOCX/XLSX review, linked forms, metadata audit, markers split across runs and exact recovery");

string externalBook=Path.Combine(root,"external.xlsx"); File.Copy(Path.Combine(fixtures,"book.xlsx"),externalBook,true);
const string externalXml="<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>qa@synthetic.invalid</t></is></c></row><row r=\"2\"><c r=\"B2\"><f>'[outside.xlsx]Sheet1'!A1</f><v>99</v></c></row></sheetData></worksheet>";
using(var package=ZipFile.Open(externalBook,ZipArchiveMode.Update)) {
    package.GetEntry("xl/worksheets/sheet1.xml")!.Delete();
    using(var stream=package.CreateEntry("xl/worksheets/sheet1.xml").Open()) stream.Write(Encoding.UTF8.GetBytes(externalXml));
    using(var stream=package.CreateEntry("xl/embeddings/oleObject1.bin").Open()) stream.Write(new byte[]{1,2,3,4});
}
var externalBatch=Batch.Run([externalBook],target,new([],Header:false));
Check(externalBatch.PolicyReport!.Status == "needsReview" && externalBatch.PolicyReport.Files[0].Unverified.Length > 0, "Partial XLSX policy status");
Check(externalBatch.Report.Contains("частично проверено") && externalBatch.Report.Contains("строк") && externalBatch.Report.Contains("2"),"External XLSX row report");
using(var package=ZipFile.OpenRead(Masked(externalBatch,".xlsx"))) {
    using var stream=package.GetEntry("xl/worksheets/sheet1.xml")!.Open(); var xml=XDocument.Load(stream);
    Check(xml.Descendants().Any(e=>e.Name.LocalName=="f"&&e.Value=="'[outside.xlsx]Sheet1'!A1")&&!xml.Root!.Value.Contains("qa@synthetic.invalid"),"Partial XLSX content");
    using var attachment=package.GetEntry("xl/embeddings/oleObject1.bin")!.Open(); Check(attachment.ReadByte()==1,"Retained attachment");
}
var legacyEngine=new Redactor([]); var docResult=LegacyWord.Transform(File.ReadAllBytes(Path.Combine(fixtures,"legacy.doc")),legacyEngine);
Check(legacyEngine.Counts.Values.Sum()>0 && docResult.Notes?.Any(n=>n.Contains("основной текст"))==true,"Legacy DOC fallback");
Pass("partial XLSX, external formula row reporting, retained attachment and DOC fallback");

// Stream >16 MiB, stable masks and cleanup on second-pass and final-map cancellation.
string large = Path.Combine(root,"large.log"); byte[] record=Encoding.UTF8.GetBytes("Contact qa@synthetic.invalid "+new string('x',4000)+"\r\n");
using(var file=File.Create(large)) for(int i=0;i<5200;i++) file.Write(record);
foreach(bool final in new[] { false,true }) {
    var previousFiles=Directory.GetFileSystemEntries(target).ToHashSet(); var previousMaps=RestoreStore.Sessions().Select(s=>s.Id).ToHashSet();
    using var stop=new CancellationTokenSource();
    var control=new WorkControl(stop.Token,p=> { if(final ? p.Stage.StartsWith("Завершение") : p.Stage.StartsWith("Обезличивание") && p.Completed>100000) stop.Cancel(); });
    try { Batch.Run([large],target,new([],Header:false,RestorePassword:final?password:null),control); throw new Exception("Cancellation ignored"); } catch(OperationCanceledException) { }
    Check(previousFiles.SetEquals(Directory.GetFileSystemEntries(target)) && previousMaps.SetEquals(RestoreStore.Sessions().Select(s=>s.Id)),"Cancelled artifacts left behind");
}
var largeBatch=Batch.Run([large],target,new([],Header:false)); int lineCount=0;
Streaming.Records(Masked(largeBatch,".log"),false,null,"",(v,_)=>{ Check(v.Contains("<EMAIL_1>")&&!v.Contains("qa@synthetic.invalid"),"Large record");lineCount++;});
Check(lineCount==5200,"Large record count"); Check(Review.File(large,new([],Header:false)).Findings.Count==1,"Large review");
Pass("20 MiB stream, stable replacements, streamed review and complete cleanup on cancellation");

// Optional Mac-produced maps. The envelope and cipher layout must be compatible.
if(args.Length>1) {
    string macRoot=args[1], maps=args[2];
    Directory.CreateDirectory(RestoreStore.DirectoryPath);
    foreach(var file in Directory.EnumerateFiles(maps,"*.map")) File.Copy(file,Path.Combine(RestoreStore.DirectoryPath,Path.GetFileName(file)),true);
    foreach(var dir in Directory.EnumerateDirectories(Path.Combine(macRoot,"out"),"LocalRedact-*")) {
        string? file=Directory.EnumerateFiles(dir,"file-0001.*").FirstOrDefault(); if(file is null) continue;
        var audit=RestoreInspection.Inspect(file,';',"Companies test password");
        Check(audit.Missing.Length==0 && audit.Known>0,"Mac map audit");
        var back=Restore.File(file,target,';',"Companies test password",audit.Fingerprint);
        Check(File.ReadAllBytes(back.Path).SequenceEqual(File.ReadAllBytes(Path.Combine(macRoot,"companies"+Path.GetExtension(file)))),"Mac exact restoration");
    }
    Pass("Mac 0.8.1 encrypted maps and exact TXT/CSV/JSON restoration");
}
if(args.Length>4) VerifyPdf();
PolicyTests.Run(root, target);
StageTwoTests.Run(root, target);
StageThreeTests.Run(root, target);
StageFourTests.Run(root, target);
StageFiveTests.Run(root, target);
await OpenCodeTests.Run(root);
Console.WriteLine("ALL TESTS PASSED");
void VerifyPdf() {
    NativeLibrary.SetDllImportResolver(typeof(Pdf).Assembly,(name,_,_)=>name is "pdfium" or "pdfium.dll"?NativeLibrary.Load(args[3]):IntPtr.Zero);
    var pdfEngine=new Redactor([]); var pdf=Pdf.Transform(File.ReadAllBytes(args[4]),pdfEngine);
    string content=Encoding.ASCII.GetString(pdf.Bytes);
    Check(pdfEngine.Audit.Snapshot().Categories.Any(c => c.Action == "pdfMask" && c.Locations.All(l => l.StartsWith("PDF · страница"))), "PDF actual action audit");
    Check(pdfEngine.Counts.GetValueOrDefault("PDF")>0&&content.StartsWith("%PDF")&&content.Contains("/Subtype /Image")&&!content.Contains("/Font"),"PDF raster masks");
    using var stop=new CancellationTokenSource(); stop.Cancel();
    try { Pdf.Transform(File.ReadAllBytes(args[4]),new Redactor([]){Control=new WorkControl(stop.Token)}); throw new Exception("PDF cancellation ignored"); } catch(OperationCanceledException) { }
    Pass("PDF masks and cancellation using the native Mac PDFium library");
    StageThreeTests.VerifyPdf();
}

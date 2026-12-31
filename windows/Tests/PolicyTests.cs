using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using LocalRedact;

internal static class PolicyTests
{
    internal static void Run(string root, string destination)
    {
        void Check(bool value, string message) { if (!value) throw new Exception("Policy: " + message); }
        void Refuse(Action action, string message) { try { action(); } catch (ProcessingException) { return; } throw new Exception("Policy did not refuse: " + message); }
        string Make(string name, string text) { string path = Path.Combine(root, name); File.WriteAllText(path, text, new UTF8Encoding(false)); return path; }
        string FileOf(BatchResult result, string ext) => Path.Combine(result.Directory, "file-0001" + ext);
        const string strict = "strict", irreversible = "irreversible-copy";
        var catalog = PolicyCatalog.Document;
        Check(catalog.Requirements.Length > 0 && catalog.Methods.Length == 5 && PolicyCatalog.Profiles.Count == 5, "catalog dimensions");
        Check(PolicyCatalog.Classify("EMAIL").Required && PolicyCatalog.Classify("PHONE").Required, "contact protection");
        Check(PolicyCatalog.CatalogHash.Length == 64 && catalog.Methods.Single(m => m.Id == "identifiers").Coverage == "partial", "version and honest method coverage");
        Check(catalog.Categories.Single(c=>c.Id=="payment.holder").Protection == "clear", "holder zero restriction retained");
        const string sample = "stage-one@synthetic.invalid +7 (999) 123-45-67 112-233-445 95";
        var engine = new Redactor([]); var detected = engine.Detect(sample); var plan = engine.CreatePlan(sample);
        Check(detected.Count == 3 && engine.Counts.Count == 0 && engine.Audit.Snapshot().Categories.Length == 0 && engine.SavedOriginals.Count == 0, "pure detection and planning");
        Refuse(() => engine.ApplyPlan(sample + "!", plan), "stale source plan");
        Refuse(() => new Redactor([], irreversible).ApplyPlan(sample, plan), "stale profile plan");
        Check(engine.ApplyPlan(sample, plan).Count == 3 && engine.Audit.Snapshot().Categories.Sum(c => c.Count) == 3, "apply plan audits once");
        Check(new Redactor([], irreversible).Text(sample) == "<REMOVED> <REMOVED> <REMOVED>", "one constant for all detected kinds");
        Refuse(() => new Redactor([], "batch-id", irreversible), "restore map forbidden by engine");
        var strictMatches = Review.TextFindings(sample, [], strict);
        Check(strictMatches.Count == 3 && strictMatches.All(f => f.Required && f.Action == "constant"), "mandatory metadata");
        Refuse(() => Review.SelectedText(sample, strictMatches, new HashSet<int> { 0 }, strict), "required exclusion");
        Refuse(() => Review.SelectedText(sample, strictMatches.Select(f => f with { Required = false }).ToArray(), new HashSet<int> { 0 }, strict), "mandatory metadata bypass");
        Refuse(() => Review.SelectedText(sample, [], new HashSet<int>(), strict), "missing required finding");
        Refuse(() => Review.SelectedText(sample, strictMatches, new HashSet<int>(), irreversible), "stale text review profile");
        string larger = "prefix " + sample.Split(' ')[0] + " suffix";
        var overlapping = Review.TextFindings(larger, [larger], strict);
        Check(overlapping.Single().Kind == "CUSTOM" && overlapping[0].Required, "mandatory inheritance on custom overlap");
        Refuse(() => Review.SelectedText(larger, overlapping, new HashSet<int> { 0 }, strict), "custom exclusion bypass");
        var complete = Review.SelectedText(sample, strictMatches, new HashSet<int>(), strict);
        Check(complete.PolicyReport!.Status == "needsReview", "draft never claims completion");
        var baseMatches = Review.TextFindings(sample, []);
        var left = Review.SelectedText(sample, baseMatches, new HashSet<int> { 0 });
        Check(left.PolicyReport!.Status == "needsReview" && left.PolicyReport.Files[0].Categories.Any(c => c.Action == "leave" && c.Count == 1), "manual exception audit");
        Check(!PolicyAudit.Describe(left.PolicyReport).Contains("stage-one@") && !JsonSerializer.Serialize(left.PolicyReport, PolicyCatalog.JsonOptions).Contains("stage-one@"), "no source values in reports");
        var gapEngine = new Redactor([], strict);
        Check(gapEngine.Transform("POLICY-PRIVATE-551", "реквизитысвидетельствазагс") == "POLICY-PRIVATE-551", "hint is not a detector");
        Check(gapEngine.Audit.Snapshot().Status == "incompleteRequired", "observed unsupported required field");
        var dob = new Redactor([], irreversible); dob.Transform("02.03.1982", "issuedby");
        Check(dob.Audit.Snapshot().Status == "needsReview", "unsupported nonmandatory field");
        var covered = new Redactor(["POLICY-PRIVATE-551"], strict); covered.Transform("POLICY-PRIVATE-551", "реквизитысвидетельствазагс");
        Check(covered.Audit.Snapshot().UnprocessedFields.Length == 0, "full manual literal covers observed value");
        var partial = new Redactor(["PRIVATE"], strict); partial.Transform("POLICY-PRIVATE-551", "реквизитысвидетельствазагс");
        Check(partial.Audit.Snapshot().UnprocessedFields.Length == 1, "partial literal does not cover full field");
        var holder = new Redactor([], strict); holder.Transform("Иванов Иван Иванович", "cardholder");
        Check(holder.Audit.Snapshot().UnprocessedFields.Length == 0 && holder.Audit.Snapshot().Categories.Single().Action == "zero", "stage 2 holder clearing satisfies field action");
        var mixedCategory = new Redactor(["arbitrary", "prefix stage-one@synthetic.invalid"], strict);
        mixedCategory.Transform("arbitrary"); mixedCategory.Transform("prefix stage-one@synthetic.invalid");
        Check(mixedCategory.Audit.Snapshot().Categories.Single().Requirements.Any(id => PolicyCatalog.Requirement(id).Obligation == "required"), "merged category retains mandatory references");
        var maps = RestoreStore.Sessions().Select(s => s.Id).ToHashSet();
        string input = Make("policy-input.txt", sample);
        Refuse(() => Batch.Run([input], destination, new([], RestorePassword: "password-090", ProfileId: irreversible)), "batch restore forbidden");
        var batch = Batch.Run([input], destination, new([], Header: false, ProfileId: irreversible));
        Check(File.ReadAllText(FileOf(batch, ".txt")) == "<REMOVED> <REMOVED> <REMOVED>" && maps.SetEquals(RestoreStore.Sessions().Select(s => s.Id)), "irreversible batch creates no map");
        using (var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(batch.Directory, "report.json")))) {
            Check(json.RootElement.GetProperty("coverage").GetArrayLength() == catalog.Requirements.Length && json.RootElement.GetProperty("catalogHash").GetString() == PolicyCatalog.CatalogHash, "machine report catalog");
            Check(json.RootElement.GetProperty("files")[0].GetProperty("categories")[0].GetProperty("locations")[0].GetString()!.Contains("Строка 1"), "stream location");
        }
        Check(!batch.Report.Contains(sample.Split(' ')[0]) && !batch.Report.Contains(root), "private values and source paths absent");
        var preview = Review.File(input, new([], Header: false));
        var decision = new FileReviewDecision(preview.Fingerprint, [], [], PolicyCatalog.Stamp());
        var stale = Batch.Run([input], destination, new([], Header: false, Reviews: new Dictionary<string, FileReviewDecision> { [input] = decision }, ProfileId: irreversible));
        Check(!File.Exists(FileOf(stale, ".txt")) && stale.PolicyReport!.Errors == 1 && stale.PolicyReport.Status == "needsReview", "stale file review profile rejected");
        var strictPreview = Review.File(input, new([], Header: false, ProfileId: strict));
        var strictDecision = new FileReviewDecision(strictPreview.Fingerprint, new(StringComparer.Ordinal) { "stage-one@synthetic.invalid" }, [], PolicyCatalog.Stamp(strict));
        var guarded = Batch.Run([input], destination, new([], Header: false, Reviews: new Dictionary<string, FileReviewDecision> { [input] = strictDecision }, ProfileId: strict));
        Check(!File.Exists(FileOf(guarded, ".txt")) && guarded.PolicyReport!.Errors == 1, "required file exclusion blocked in core");
        string duplicate = Make("policy-duplicate.csv", "note;email\r\nprivate-literal;private-literal\r\n");
        var duplicateReview = Review.File(duplicate, new(["private-literal"], ';', true, ProfileId: strict));
        Check(duplicateReview.Findings.Single().Required, "unique file review upgrades required repeated value");
        string jsonPath = Make("policy.json", "{\"реквизитысвидетельствазагс\":\"POLICY-PRIVATE-551\",\"issuedby\":\"02.03.1982\",\"сведенияовоинскомучете\":123}");
        var jsonBatch = Batch.Run([jsonPath], destination, new([], ProfileId: strict));
        var gaps = jsonBatch.PolicyReport!.Files[0].UnprocessedFields;
        Check(jsonBatch.PolicyReport.Status == "incompleteRequired" && gaps.Length == 3 && gaps.All(f => f.Locations[0].StartsWith("JSON · значение ")), "JSON unsupported field locations");
        string csv = Make("policy.csv", "email;реквизитысвидетельствазагс;issuedby\r\nstage-one@synthetic.invalid;POLICY-PRIVATE-551;02.03.1982\r\n");
        var csvBatch = Batch.Run([csv], destination, new([], ';', true, ProfileId: strict));
        Check(csvBatch.PolicyReport!.Status == "incompleteRequired" && csvBatch.PolicyReport.Files[0].UnprocessedFields.Any(f => f.Locations.Contains("CSV · запись 2, столбец 2")), "CSV hint and exact location");
        // XLSX key names must reach the same hint logic as CSV and JSON, including shared strings.
        foreach (bool shared in new[] { false, true }) {
            string xlsx = Path.Combine(root, "policy-" + shared + ".xlsx");
            File.Copy(Path.Combine(SyntheticFixtures.Create(root), "book.xlsx"), xlsx, true);
            string cell = shared ? "<c r=\"A2\" t=\"s\"><v>0</v></c>" : "<c r=\"A2\" t=\"inlineStr\"><is><t>POLICY-PRIVATE-551</t></is></c>";
            using (var package = ZipFile.Open(xlsx, ZipArchiveMode.Update)) {
                package.GetEntry("xl/worksheets/sheet1.xml")!.Delete();
                using (var stream = package.CreateEntry("xl/worksheets/sheet1.xml").Open()) stream.Write(Encoding.UTF8.GetBytes("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>реквизитысвидетельствазагс</t></is></c></row><row r=\"2\">" + cell + "</row></sheetData></worksheet>"));
                if (shared) { package.GetEntry("xl/sharedStrings.xml")?.Delete(); using var stream = package.CreateEntry("xl/sharedStrings.xml").Open(); stream.Write(Encoding.UTF8.GetBytes("<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><si><t>POLICY-PRIVATE-551</t></si></sst>")); }
            }
            var book = Batch.Run([xlsx], destination, new([], Header: true, ProfileId: strict));
            Check(book.PolicyReport!.Status == "incompleteRequired" && book.PolicyReport.Files[0].UnprocessedFields.Any(f => f.Locations.Any(l => l.Contains("ячейка A2"))), "XLSX hint " + shared);
        }
        var largeAudit = new Redactor([]);
        for (int i = 0; i < 80; i++) { largeAudit.Location = "Строка " + (i + 1); largeAudit.Transform("stage-one@synthetic.invalid"); }
        var count = largeAudit.Audit.Snapshot().Categories.Single();
        Check(count.Count == 80 && count.Locations.Length == 50, "bounded location samples and full counters");
        string contextInput = "stage-one@synthetic.invalid private-neighbor nearby@synthetic.invalid";
        var contextPlan = new Redactor([]).CreatePlan(contextInput);
        string context = ProcessingPlanner.SanitizedContext(contextPlan.Findings[0]);
        Check(!context.Contains("private-neighbor") && !context.Contains("@") && context.Contains("[скрыто]"), "restore context scrubs nearby recognized values");
        var mapped = Batch.Run([Make("policy-map.txt", contextInput)], destination, new([], Header: false, RestorePassword: "password-090"));
        var audit = RestoreInspection.Inspect(FileOf(mapped, ".txt"), ',', "password-090");
        var archive = RestoreStore.LoadArchive(audit.BatchId!, "password-090");
        Check(archive.Files.SelectMany(f => f.Contexts.Values).All(c => !c.Contains("@")) && archive.Originals.Values.Contains("stage-one@synthetic.invalid"), "new map contexts sanitized, originals restorable");
        Console.WriteLine("PASS stage 1 catalog, profiles, pure plans, mandatory guards, field gaps, reports, locations, bounded audit and restoration contexts");
    }
}

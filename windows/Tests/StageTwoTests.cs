using LocalRedact;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using System.Xml.Linq;

internal static class StageTwoTests
{
    internal static void Run(string root, string destination)
    {
        void Check(bool condition, string message) { if (!condition) throw new Exception("Stage 2: " + message); }
        string Make(string name, string value) { string p = Path.Combine(root, name); File.WriteAllText(p, value, new UTF8Encoding(false)); return p; }
        string Output(BatchResult b, string ext) => Path.Combine(b.Directory, "file-0001" + ext);
        (string Key, string Value, string Kind)[] cases = [
            ("dob", "12.03.1982", "DOB"), ("address", "г. Москва, ул. Тестовая, д. 10", "ADDRESS"),
            ("omspolicy", "POLICY-551-ONLY-FIXTURE", "INSURANCE"), ("courtcase", "12345/26/77001-ИП", "COURT"),
            ("citizenship", "Тестовое гражданство", "CITIZEN"), ("militaryid", "АБ1234567", "MILITARY"),
            ("salary", "150 000 руб.", "INCOME"), ("position", "старший специалист", "JOB"), ("education", "высшее техническое", "EDUCATION"),
            ("ogrn", "1027700000000", "OGRN"), ("kpp", "770101001", "KPP"), ("okpo", "12345678", "OKPO"),
            ("swift", "TESTXX22XXX", "SWIFT"), ("lei", "123400SYNTHETIC000001", "LEI"), ("giin", "SYNTHETIC.00000.LE.000", "GIIN"),
            ("ssn", "123-45-6789", "TAXID"), ("bik", "044525225", "BIK"), ("contractnumber", "Д-26/0042", "CONTRACT"),
            ("loanamount", "900 000 руб.", "AMOUNT"), ("interestrate", "18.5 %", "RATE"), ("host", "db-private.internal", "HOST"),
            ("port", "5432", "PORT"), ("database", "client_records_test", "DB"), ("sessionid", "session-551-test", "SESSION"),
            ("deviceid", "device-551-test", "DEVICE"), ("useragent", "TestBrowser/1.0 (Synthetic only)", "USERAGENT"),
            ("password", "synth-secret-551", "SECRET"), ("apikey", "synth-api-551", "TOKEN"), ("cookie", "sid=private-cookie; pref=1", "COOKIE"),
            ("cvv", "537", "CVV"), ("pin", "5829", "PIN"), ("cardholder", "Иванов Иван Иванович", "HOLDER"),
            ("expiry", "12/29", "EXPIRY"), ("servicecode", "201", "SERVICE"), ("track1", "%B4111111111111111^TEST/USER^29122010000000000000?", "TRACK"),
            ("cardkeyword", "Кодовая фраза тест", "KEYWORD")
        ];
        foreach (var c in cases)
        {
            var engine = new Redactor([]); var plan = engine.CreatePlan(c.Value, c.Key);
            Check(plan.Findings.Length == 1 && plan.Findings[0].Detection.Kind == c.Kind && plan.Findings[0].Detection.Length == c.Value.Length, "typed field " + c.Key);
            string actual = engine.Display(engine.Transform(c.Value, c.Key));
            string action = plan.Findings[0].Action;
            Check(action == "zero" ? actual == "" : action == "constant" ? actual == "<REMOVED>" : actual.StartsWith('<' + c.Kind + "_"), "field action " + c.Key + ": " + actual);
            Check(!actual.Contains(c.Value, StringComparison.Ordinal), "field original removed " + c.Key);
        }
        foreach (var rule in PolicyCatalog.Document.FieldRules!)
        foreach (var alias in rule.Aliases)
            Check(new Redactor([]).CreatePlan("opaque-fixture-value", alias).Findings.Single().Detection.Kind == rule.Kind, "field alias " + alias);
        (string Input, string Value, string Kind)[] labeled = [
            ("Год рождения: 1982", "1982", "DOB"),
            ("Адрес места жительства: г. Тестовый, ул. Примерная, 10", "г. Тестовый, ул. Примерная, 10", "ADDRESS"),
            ("Дата рождения: 12 марта 1982; заметка", "12 марта 1982", "DOB"),
            ("Адрес: г. Москва, ул. Тестовая, д. 10; комментарий", "г. Москва, ул. Тестовая, д. 10", "ADDRESS"),
            ("Полис ОМС: POLICY-551", "POLICY-551", "INSURANCE"),
            ("ФССП: 12345/26/77001-ИП", "12345/26/77001-ИП", "COURT"),
            ("ОГРН: 1027700000000", "1027700000000", "OGRN"),
            ("КПП = 770101001", "770101001", "KPP"),
            ("User-Agent: TestBrowser/1.0 (Fixture)", "TestBrowser/1.0 (Fixture)", "USERAGENT"),
            ("Cookie: sid=abc; user=private; expires=tomorrow", "sid=abc; user=private; expires=tomorrow", "COOKIE"),
            ("Authorization: Basic c3ludGg6c2VjcmV0", "Basic c3ludGg6c2VjcmV0", "SECRET"),
            ("password=\"part one; part two\\\"tail\"; safe=42", "part one; part two\\\"tail", "SECRET"),
            ("CVV: 537; PIN: 5829", "537", "CVV"),
            ("Имя держателя карты: Иванов Иван Иванович; expiry: 12/29", "Иванов Иван Иванович", "HOLDER")
        ];
        foreach (var c in labeled)
        {
            var findings = Review.TextFindings(c.Input, []);
            Check(findings.Any(f => f.Value == c.Value && f.Kind == c.Kind), "label " + c.Input + " -> " + string.Join(" | ", findings.Select(f => f.Kind + ":" + f.Value)));
            var result = Review.SelectedText(c.Input, findings, new HashSet<int>());
            Check(!result.Text.Contains(c.Value, StringComparison.Ordinal), "selected label action " + c.Kind);
        }
        const string ordinary = "Дата 2026-11-19; версия 12/29; число 537; сумма 42; ID 12345678; срок проекта 2030-01-01";
        Check(Review.TextFindings(ordinary, []).Count == 0, "unlabeled short values and ordinary dates retained");
        Check(Review.TextFindings("Дата рождения: неизвестно", []).Count == 0, "unstructured DOB is not claimed without date-shaped value");
        string jwt = "eyJhbGciOiJub25lIn0.eyJzdWIiOiJzeW50aGV0aWMifQ.";
        Check(new Redactor([]).Text(jwt) == "<REMOVED>", "standalone JWT-like token");
        Check(new Redactor([]).Text("Bearer abcDEF12345") == "<REMOVED>", "standalone Bearer");
        foreach (string url in new[] { "https://user:secret@synth.invalid/path", "https://synth.invalid/path?access_token=private551" })
            Check(new Redactor([]).Text(url) == "<REMOVED>", "URL secret never receives reversible label");
        Check(new Redactor([]).Text("192.0.2.1:5432") == "<IP_1>:<PORT_1>", "IP endpoint port");
        Check(Review.TextFindings("192.0.2.1:70000", []).All(f => f.Kind != "PORT"), "out-of-range port is not claimed");
        string merged = "prefix password=synth-secret-551 suffix";
        foreach (var profile in PolicyCatalog.Profiles)
        {
            var matches = Review.TextFindings(merged, [merged], profile.Id);
            Check(matches.Single().Action == "constant" && matches[0].Protection == "irreversible", "dictionary overlap retains secret constraint " + profile.Id);
            Check(Review.SelectedText(merged, matches, new HashSet<int>(), profile.Id).Text == "<REMOVED>", "selected overlap secret " + profile.Id);
            var forged = new ReviewFinding(0, 0, merged.Length, merged, "CUSTOM", merged, null, "Ручная отметка");
            Check(Review.SelectedText(merged, [forged], new HashSet<int>(), profile.Id).Text == "<REMOVED>", "manual span cannot downgrade secret " + profile.Id);
            var clearing = new Redactor(["prefix Имя держателя карты: Иванов Иван Иванович"] , profile.Id);
            Check(clearing.Text("prefix Имя держателя карты: Иванов Иван Иванович") == "", "manual span inherits clearing " + profile.Id);
        }
        string secretJson = JsonSerializer.Serialize(new Dictionary<string, object> { ["email"] = "public-fixture@synthetic.invalid", ["password"] = "synth-secret-551", ["cvv"] = 537, ["pin"] = "5829", ["cardholder"] = "TEST HOLDER", ["expiry"] = "12/29", ["servicecode"] = 201, ["token"] = jwt, ["cookie"] = "sid=private551; pref=1" });
        var batch = Batch.Run([Make("stage-two.json", secretJson)], destination, new([], RestorePassword: "Stage two password"));
        using (var data = JsonDocument.Parse(File.ReadAllText(Output(batch, ".json")))) {
            var o = data.RootElement; Check(o.GetProperty("password").GetString() == "<REMOVED>" && o.GetProperty("cvv").GetString() == "<REMOVED>", "JSON irreversible numeric secret");
            Check(o.GetProperty("cardholder").GetString() == "" && o.GetProperty("expiry").GetString() == "" && o.GetProperty("servicecode").GetString() == "", "JSON empty values, not empty marker brackets");
        }
        var inspect = RestoreInspection.Inspect(Output(batch, ".json"), ',', "Stage two password");
        var map = RestoreStore.LoadArchive(inspect.BatchId!, "Stage two password");
        Check(map.Originals.Count == 1 && map.Originals.Values.Single() == "public-fixture@synthetic.invalid", "map contains only reversible field");
        string report = File.ReadAllText(Path.Combine(batch.Directory, "report.json"));
        foreach (var secret in new[] { "synth-secret-551", "TEST HOLDER", jwt, "private551", "5829" }) Check(!report.Contains(secret), "report has no secret " + secret);
        Check(batch.PolicyReport!.Files[0].Categories.Any(c => c.Action == "zero") && batch.PolicyReport.Files[0].Categories.Any(c => c.Action == "constant"), "audit differentiates clearing and constant");
        var restored = Restore.File(Output(batch, ".json"), destination, ',', "Stage two password", inspect.Fingerprint);
        string restoredText = File.ReadAllText(restored.Path);
        Check(restoredText.Contains("public-fixture@synthetic.invalid") && !restoredText.Contains("synth-secret-551") && !restoredText.Contains("TEST HOLDER"), "restoration never resurrects protected secrets");
        var raster = new Redactor([]); Check(raster.Ranges("CVV: 537; Имя держателя карты: TEST HOLDER").Count() == 2 && raster.Audit.Snapshot().Categories.All(c => c.Action == "pdfMask"), "card data uses actual PDF mask action");
        var previousMaps = RestoreStore.Sessions().Select(s => s.Id).ToHashSet();
        var only = Batch.Run([Make("only-secret.txt", "password=\"synth-secret-551\"; CVV: 537")], destination, new([], Header: false, RestorePassword: "Stage two password"));
        Check(previousMaps.SetEquals(RestoreStore.Sessions().Select(s => s.Id)), "only-secret batch creates no empty map");
        Check(!File.ReadAllText(Output(only, ".txt")).Contains("synth-secret-551"), "stream secret redaction");
        // A shared string used in CVV and another field must never become reversible, irrespective of column order.
        foreach (bool reverse in new[] { false, true })
        foreach (bool untyped in new[] { false, true }) {
            string xlsx = Path.Combine(root, "shared-secret-" + reverse + "-" + untyped + ".xlsx"); File.Copy(Path.Combine(SyntheticFixtures.Create(root), "book.xlsx"), xlsx, true);
            using (var zip = ZipFile.Open(xlsx, ZipArchiveMode.Update)) {
                string other = untyped ? "note" : "email";
                string[] headers = reverse ? [other, "cvv"] : ["cvv", other];
                string xml = "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>" + headers[0] + "</t></is></c><c r=\"B1\" t=\"inlineStr\"><is><t>" + headers[1] + "</t></is></c></row><row r=\"2\"><c r=\"A2\" t=\"s\"><v>0</v></c><c r=\"B2\" t=\"s\"><v>0</v></c></row></sheetData></worksheet>";
                zip.GetEntry("xl/worksheets/sheet1.xml")!.Delete(); using (var s = zip.CreateEntry("xl/worksheets/sheet1.xml").Open()) s.Write(Encoding.UTF8.GetBytes(xml));
                zip.GetEntry("xl/sharedStrings.xml")?.Delete(); using (var s = zip.CreateEntry("xl/sharedStrings.xml").Open()) s.Write(Encoding.UTF8.GetBytes("<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><si><t>cvv-shared-fixture-551</t></si></sst>"));
            }
            var result = Batch.Run([xlsx], destination, new([], RestorePassword: "Stage two password"));
            Check(result.PolicyReport!.Status == "needsReview" && (result.Report.Contains("разных типов") || result.Report.Contains("вне чувствительного поля")), "shared field conflict reported");
            using var output = ZipFile.OpenRead(Output(result, ".xlsx")); using var stream = output.GetEntry("xl/sharedStrings.xml")!.Open();
            Check(!XDocument.Load(stream).Root!.Value.Contains("cvv-shared-fixture-551"), "shared secret removed regardless of order");
        }
        // Word run boundaries must not split the context signature or break empty-value actions.
        string word = Path.Combine(root, "card-fields.docx"); File.Copy(Path.Combine(SyntheticFixtures.Create(root), "doc.docx"), word, true);
        using (var zip = ZipFile.Open(word, ZipArchiveMode.Update)) {
            zip.GetEntry("word/document.xml")!.Delete(); using var s = zip.CreateEntry("word/document.xml").Open(); s.Write(Encoding.UTF8.GetBytes("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>Имя держателя карты: </w:t></w:r><w:r><w:t>TEST HOLDER</w:t></w:r></w:p><w:p><w:r><w:t>CV</w:t></w:r><w:r><w:t>V: 537</w:t></w:r></w:p></w:body></w:document>"));
        }
        var wordBatch = Batch.Run([word], destination, new([]));
        using (var zip = ZipFile.OpenRead(Output(wordBatch, ".docx"))) { using var s = zip.GetEntry("word/document.xml")!.Open(); var xml = XDocument.Load(s); Check(!xml.Root!.Value.Contains("TEST HOLDER") && !xml.Root.Value.Contains("537"), "Word split-run card processing"); }
        string pem = Make("private-marker.txt", "-----BEGIN PRIVATE KEY-----\nUNHANDLED-KEY-BLOCK\n-----END PRIVATE KEY-----");
        var partialKey = Batch.Run([pem], destination, new([], Header: false));
        Check(!File.ReadAllText(Output(partialKey, ".txt")).Contains("UNHANDLED-KEY-BLOCK") && partialKey.PolicyReport!.Files[0].Fragments!.Single().Starts == 1, "stage 3 now hides complete multiline key block");
        var denseInput = string.Join("; ", Enumerable.Repeat("token=synthetic551", 2000));
        var denseMatches = Review.TextFindings(denseInput, [], "strict");
        Check(Review.SelectedText(denseInput, denseMatches, new HashSet<int>(), "strict").Count == 2000, "dense text processing with protected ranges");
        Console.WriteLine("PASS stage 2: 37 typed fields, labels, negatives, irreversible floors, manual overlap, JSON, maps, shared XLSX, Word, PEM warnings and dense input");
    }
}

using LocalRedact;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using System.Xml.Linq;

internal static class StageThreeTests
{
    internal static void VerifyPdf() {
        // Two pages: a block starts on page one and ends on page two. This release masks the remainder of the PDF.
        var objects = new[] {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << /Font << /F1 5 0 R >> >> /Contents 6 0 R >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << /Font << /F1 5 0 R >> >> /Contents 7 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
        }.ToList();
        foreach(string text in new[]{"BT /F1 10 Tf 10 180 Td (-----BEGIN PRIVATE KEY-----) Tj 0 -20 Td (page-one-private-payload) Tj ET", "BT /F1 10 Tf 10 180 Td (page-two-private-payload) Tj 0 -20 Td (-----END PRIVATE KEY-----) Tj ET"})
            objects.Add("<< /Length "+Encoding.ASCII.GetByteCount(text)+" >>\nstream\n"+text+"\nendstream");
        var pdf=new StringBuilder("%PDF-1.4\n");var offsets=new List<int>();
        for(int i=0;i<objects.Count;i++){offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));pdf.Append(i+1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");}
        int xref=Encoding.ASCII.GetByteCount(pdf.ToString());pdf.Append("xref\n0 ").Append(objects.Count+1).Append("\n0000000000 65535 f \n");foreach(int offset in offsets)pdf.Append(offset.ToString("0000000000")).Append(" 00000 n \n");
        pdf.Append("trailer\n<< /Size ").Append(objects.Count+1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        var engine=new Redactor([]);var result=Pdf.Transform(Encoding.ASCII.GetBytes(pdf.ToString()),engine);
        if(!engine.UnclosedFragmentDetected||result.Unverified?.Count(s=>s.Contains("скрыта целиком"))!=2)throw new Exception("PDF cross-page fragment did not trigger full remainder masking");
        // Decode the image streams to verify both pages contain only black pixels, not hidden live text/graphics.
        string raw=Encoding.Latin1.GetString(result.Bytes);int imageCount=0;
        foreach(System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(raw,@"/Subtype /Image[^>]+/Length ([0-9]+) >>\nstream\n")) {
            int length=int.Parse(match.Groups[1].Value);using var input=new MemoryStream(result.Bytes,match.Index+match.Length,length);using var z=new ZLibStream(input,CompressionMode.Decompress);using var pixels=new MemoryStream();z.CopyTo(pixels);
            if(pixels.ToArray().Any(b=>b!=0))throw new Exception("PDF fragment page contains visible pixel data");imageCount++;
        }
        if(imageCount!=2)throw new Exception("Expected two raster images in PDF fragment result");
        Console.WriteLine("PASS stage 3 native PDF cross-page block: both raster pages fully black and boundary warning reported");
    }
    internal static void Run(string root, string destination)
    {
        void Check(bool value, string message) { if (!value) throw new Exception("Stage 3: " + message); }
        void Refuse(Action action, string message) { try { action(); } catch (ProcessingException) { return; } throw new Exception("Stage 3 did not refuse " + message); }
        string Make(string name, string text) { string path=Path.Combine(root,name);File.WriteAllText(path,text,new UTF8Encoding(false));return path; }
        string Out(BatchResult b,string ext)=>Path.Combine(b.Directory,"file-0001"+ext);
        const string secret="payload-without-any-known-pattern-551";
        const string pem="-----BEGIN PRIVATE KEY-----\r\npayload-without-any-known-pattern-551\r\n-----END PRIVATE KEY-----";
        Check(FragmentCatalog.Templates.Count==5,"five templates");
        var engine=new Redactor([]);var plan=engine.CreatePlan(pem);
        Check(plan.Findings.Single().Detection.Fragment is not null && plan.Findings[0].Locked && engine.Counts.Count==0,"pure full block planning");
        string output=engine.Text("before\r\n"+pem+"\r\nafter");
        Check(!output.Contains(secret)&&output.StartsWith("before\r\n<REMOVED>")&&output.EndsWith("\r\nafter")&&output.Count(c=>c=='\n')==4,"PEM entire content and line endings");
        var matches=Review.TextFindings(pem,[]);
        Check(matches.Single().Fragment is not null,"text preview shows full block");
        Refuse(()=>Review.SelectedText(pem,matches,new HashSet<int>{matches[0].Id}),"block exclusion");
        Refuse(()=>Review.SelectedText(pem,[],new HashSet<int>()),"missing block in manual decisions");
        Check(!Review.SelectedText(pem,matches,new HashSet<int>()).Text.Contains(secret),"selected whole block");
        var missing=Review.SelectedText("before\n-----BEGIN PRIVATE KEY-----\n"+secret,Review.TextFindings("before\n-----BEGIN PRIVATE KEY-----\n"+secret,[]),new HashSet<int>());
        Check(missing.PolicyReport!.Status=="needsReview"&&!missing.Text.Contains(secret),"unterminated block masks tail and reports");
        string nested="[CONFIDENTIAL]\nouter\n[CONFIDENTIAL]\ninner\n[/CONFIDENTIAL]\nstill-private\n[/CONFIDENTIAL]\nsafe";
        var nestedResult=new Redactor([]);string nestedOutput=nestedResult.Text(nested);
        Check(!nestedOutput.Contains("still-private")&&!nestedOutput.Contains("inner")&&nestedOutput.EndsWith("safe")&&nestedResult.Audit.Snapshot().Status=="needsReview","nested same-marker blocks");
        var orphan=new Redactor([]);orphan.Text("[/CONFIDENTIAL]\ntext");Check(orphan.Audit.Snapshot().Status=="needsReview","orphan boundary reported");
        // Scope state advances only on committed plans; a repeated old plan is rejected.
        var scoped=new Redactor([]);using(scoped.BeginFragmentScope()){
            var first=scoped.CreatePlan("[CONFIDENTIAL]");var duplicate=scoped.CreatePlan("[CONFIDENTIAL]");
            Check(first.Findings.Count()==duplicate.Findings.Count(),"scope preview purity");scoped.ApplyPlan("[CONFIDENTIAL]",first);
            Refuse(()=>scoped.ApplyPlan("[CONFIDENTIAL]",duplicate),"stale scope version");
            Check(scoped.Display(scoped.Transform(secret))=="","continued block content is empty");scoped.Transform("[/CONFIDENTIAL]");
        }
        var custom=new BlockRule("fixture-551","Private fixture label","START PRIVATE","END PRIVATE","BLOCKUSER");var settings=new FragmentSettings("general",[custom]);
        Check(!new Redactor([],PolicyCatalog.BasicProfileId,settings).Text("START PRIVATE\n"+secret+"\nEND PRIVATE\nsafe").Contains(secret),"custom literal boundaries");
        Refuse(()=>FragmentCatalog.Snapshot(new("general",[custom with { End=custom.Start }])),"ambiguous rule");
        Refuse(()=>FragmentCatalog.Snapshot(new("general",[custom with { Start="[CONFIDENTIAL]" }])),"duplicate built-in start");
        var library=new BlockLibrary();library.Save([custom]);Check(new BlockLibrary().Rules.Single()==custom,"persistent block library");
        string libraryPath=Path.Combine(AppStorage.Root,"BlockRules-v1.json");string original=File.ReadAllText(libraryPath);File.WriteAllText(libraryPath,"broken");var broken=new BlockLibrary();Refuse(()=>broken.Save([]),"corrupt library overwrite");Check(File.ReadAllText(libraryPath)=="broken","corrupt library preserved");File.WriteAllText(libraryPath,original);
        foreach(var (id,paragraph,field) in new[]{("personnel","Медицинское заключение: ","medicalreport"),("banking","Банковская операция: ","bankoperations"),("legal","Судебное постановление: ","courtmaterials"),("technical","Конфигурация СЗИ: ","securityconfiguration")}){
            var config=new FragmentSettings(id);var redactor=new Redactor([],PolicyCatalog.BasicProfileId,config);
            Check(!redactor.Text(paragraph+secret+"\nsafe").Contains(secret),"template paragraph "+id);
            Check(new Redactor([]).Text(paragraph+secret).Contains(secret),"unselected template does not blanket-mask "+id);
            var typed=new Redactor([],PolicyCatalog.BasicProfileId,config);Check(typed.Display(typed.Transform(secret,field))=="<REMOVED>","template field "+id);
        }
        var hr=new FragmentSettings("personnel");var found=Review.TextFindings("Медицинское заключение: "+secret,[],fragments:hr);
        Refuse(()=>Review.SelectedText("Медицинское заключение: "+secret,found,new HashSet<int>(),fragments:new("banking")),"template change");
        string path=Make("fragment-stream.txt","public-fixture@synthetic.invalid\n"+pem+"\nsafe\n");var file=Batch.Run([path],destination,new([],Header:false,RestorePassword:"Stage three password"));
        Check(!File.ReadAllText(Out(file,".txt")).Contains(secret),"streamed full block");
        var audit=RestoreInspection.Inspect(Out(file,".txt"),',',"Stage three password");var archive=RestoreStore.LoadArchive(audit.BatchId!,"Stage three password");
        Check(archive.Originals.Values.SequenceEqual(["public-fixture@synthetic.invalid"]),"block content never in map");
        Check(!File.ReadAllText(Path.Combine(file.Directory,"report.json")).Contains(secret)&&file.PolicyReport!.TemplateId=="general"&&file.PolicyReport.Files[0].Fragments!.Single().Starts==1,"structured fragment report without original payload");
        var preview=Review.File(path,new([],Header:false));var decision=new FileReviewDecision(preview.Fingerprint,[],[],PolicyCatalog.Stamp());
        var stale=Batch.Run([path],destination,new([],Header:false,Reviews:new Dictionary<string,FileReviewDecision>{[path]=decision},Fragments:hr));Check(!File.Exists(Out(stale,".txt"))&&stale.PolicyReport!.Errors==1,"stale file template review rejected");
        string json=Make("fragment.json","{\"medicalreport\":{\"summary\":\""+secret+"\",\"measurements\":[12,true,null,{\"private\":\"nested-551\"}]},\"safe\":42}");
        var jsonBatch=Batch.Run([json],destination,new([],Fragments:hr));using(var doc=JsonDocument.Parse(File.ReadAllText(Out(jsonBatch,".json")))){
            var o=doc.RootElement;Check(o.GetProperty("medicalreport").ValueKind==JsonValueKind.Object&&o.GetProperty("medicalreport").GetProperty("measurements").GetArrayLength()==4&&o.GetProperty("safe").GetInt32()==42,"JSON subtree structure preserved");
            Check(!o.GetRawText().Contains(secret)&&!o.GetRawText().Contains("nested-551"),"JSON all nested leaves hidden");
        }
        string csv=Make("fragment.csv","note;safe\r\n\"START PRIVATE\r\n"+secret+"\r\nEND PRIVATE\";visible\r\n");var csvBatch=Batch.Run([csv],destination,new([], ';',true,Fragments:settings));Check(!File.ReadAllText(Out(csvBatch,".csv")).Contains(secret)&&File.ReadAllText(Out(csvBatch,".csv")).Contains("visible"),"multiline CSV isolated cell scope");
        // Word body blocks span paragraphs, with formatting splitting the boundary string.
        string word=Path.Combine(root,"fragment.docx");File.Copy(Path.Combine(SyntheticFixtures.Create(root),"doc.docx"),word,true);
        using(var zip=ZipFile.Open(word,ZipArchiveMode.Update)){zip.GetEntry("word/document.xml")!.Delete();using var s=zip.CreateEntry("word/document.xml").Open();s.Write(Encoding.UTF8.GetBytes("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>[CONFI</w:t></w:r><w:r><w:t>DENTIAL]</w:t></w:r></w:p><w:p><w:r><w:t>"+secret+"</w:t></w:r></w:p><w:p><w:r><w:t>[/CONFIDENTIAL]</w:t></w:r></w:p><w:p><w:r><w:t>safe</w:t></w:r></w:p></w:body></w:document>"));}
        var wb=Batch.Run([word],destination,new([]));using(var zip=ZipFile.OpenRead(Out(wb,".docx"))){using var s=zip.GetEntry("word/document.xml")!.Open();var xml=XDocument.Load(s);Check(!xml.Root!.Value.Contains(secret)&&xml.Root.Value.Contains("safe")&&xml.Descendants().Count(e=>e.Name.LocalName=="p")==4,"Word block across paragraphs, structure retained");}
        // XLSX uses full rows for marker-delimited blocks; unsupported formulas still remain flagged.
        string book=Path.Combine(root,"fragment.xlsx");File.Copy(Path.Combine(SyntheticFixtures.Create(root),"book.xlsx"),book,true);
        using(var zip=ZipFile.Open(book,ZipArchiveMode.Update)){zip.GetEntry("xl/worksheets/sheet1.xml")!.Delete();using var s=zip.CreateEntry("xl/worksheets/sheet1.xml").Open();string[] values=["[CONFIDENTIAL]",secret,"[/CONFIDENTIAL]","safe"];s.Write(Encoding.UTF8.GetBytes("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>"+string.Concat(values.Select((v,i)=>$"<row r=\"{i+1}\"><c r=\"A{i+1}\" t=\"inlineStr\"><is><t>{v}</t></is></c>"+(i==1 ? "<c r=\"B2\"><f>&quot;formula-only-private-552&quot;</f><v>7</v></c>" : "")+"</row>"))+"</sheetData></worksheet>"));}
        var bb=Batch.Run([book],destination,new([],Header:false));using(var zip=ZipFile.OpenRead(Out(bb,".xlsx"))){using var s=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();var xml=XDocument.Load(s);Check(!xml.Root!.Value.Contains(secret)&&xml.Root.Value.Contains("safe")&&xml.Descendants().Count(e=>e.Name.LocalName=="row")==4,"XLSX rows inside markers");}
        Check(bb.Report.Contains("\u0444\u043e\u0440\u043c\u0443\u043b\u0430 \u043e\u0441\u0442\u0430\u0432\u043b\u0435\u043d\u0430"),"formula inside fragment explicitly reported as retained");
        Check(bb.PolicyReport!.Status=="needsReview"&&bb.Report.Contains("строка скрыта"),"XLSX row masking explicitly reported");
        var scopeLocations=new Redactor([]);string large=Make("fragment-large.log","START PRIVATE\n");using(var s=new FileStream(large,FileMode.Append)){byte[] line=Encoding.UTF8.GetBytes(secret+new string('x',4000)+"\n");for(int i=0;i<4300;i++)s.Write(line);s.Write(Encoding.UTF8.GetBytes("END PRIVATE\nsafe\n"));}
        var largeResult=Batch.Run([large],destination,new([],Header:false,Fragments:settings));Check(new FileInfo(large).Length>Redactor.MaxInputBytes&&!File.ReadAllText(Out(largeResult,".log")).Contains(secret)&&largeResult.PolicyReport!.Files[0].Fragments!.Single().Starts==1,"large streamed block above 16 MiB");
        string clipped=Make("fragment-open.log","START PRIVATE\n"+secret);var clippedResult=Batch.Run([clipped],destination,new([],Header:false,Fragments:settings));Check(clippedResult.PolicyReport!.Status=="needsReview"&&!File.ReadAllText(Out(clippedResult,".log")).Contains(secret),"missing EOF delimiter reported after streaming scope finishes");
        var priorFiles=Directory.GetFileSystemEntries(destination).ToHashSet();var priorMaps=RestoreStore.Sessions().Select(s=>s.Id).ToHashSet();
        using(var cancel=new CancellationTokenSource()) {
            var work=new WorkControl(cancel.Token,p=>{if(p.Stage.StartsWith("Обезличивание")&&p.Completed>100000)cancel.Cancel();});
            try { Batch.Run([large],destination,new([],Header:false,Fragments:settings),work);throw new Exception("Stage 3 cancellation ignored"); } catch(OperationCanceledException) {}
        }
        Check(priorFiles.SetEquals(Directory.GetFileSystemEntries(destination))&&priorMaps.SetEquals(RestoreStore.Sessions().Select(s=>s.Id)),"cancelled block left no package or map");
        Console.WriteLine("PASS stage 3: templates, custom blocks, pure scope plans, EOF/nesting, JSON/CSV/Word/XLSX, maps, review binding and >16 MiB streaming blocks");
    }
}

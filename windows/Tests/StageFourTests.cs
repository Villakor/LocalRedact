using LocalRedact;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using System.Xml.Linq;
using System.Security.Cryptography;

internal static class StageFourTests
{
    internal static void Run(string root,string destination) {
        void Check(bool c,string m){if(!c)throw new Exception("Stage 4: "+m);}
        void Refuse(Action a,string m){try{a();}catch(ProcessingException){return;}throw new Exception("Stage 4 did not refuse "+m);}
        string Make(string name,string value){string p=Path.Combine(root,name);File.WriteAllText(p,value,new UTF8Encoding(false));return p;}
        string Out(BatchResult b,string ext)=>Path.Combine(b.Directory,"file-0001"+ext);
        const string password="Stage four password";
        foreach(string mode in new[]{"format-shape","format-first"}) {
            var generator=new FormatShapes();
            foreach(var pair in new[]{("Иванов Иван Иванович","NAME"),("qa551@example.invalid","EMAIL"),("192.168.100.100","IP"),("2001:db8::abcd","IP"),("AA:BB:CC:11:22:33","MAC"),("31.12.1982","DOB"),("1982-12-31","DOB"),("+7 (999) 123-45-67","PHONE")}) {
                var r=generator.Get(pair.Item1,pair.Item2,mode=="format-first");Check(r.Value is not null&&r.Value.Length==pair.Item1.Length&&r.Value!=pair.Item1,"length and change "+pair.Item2);
                if(mode=="format-first")Check(r.Value![0]==pair.Item1[0],"first symbol");
                for(int i=0;i<pair.Item1.Length;i++)if(!char.IsLetterOrDigit(pair.Item1[i]))Check(r.Value![i]==pair.Item1[i],"punctuation "+pair.Item2);
                Check(generator.Get(pair.Item1,pair.Item2,mode=="format-first").Value==r.Value,"stable within run");
            }
            var e=new Redactor([],mode);string sample="Иванов Иван Иванович; qa551@example.invalid; CVV: 537; PIN: 5829; Имя держателя карты: TEST HOLDER";
            string masked=e.Text(sample);Check(!masked.Contains("Иванов")&&!masked.Contains("qa551@example.invalid")&&masked.Contains("<REMOVED>")&&!masked.Contains("TEST HOLDER"),"protection floors "+mode);
            var shortPan=new Redactor([],mode);Check(shortPan.Display(shortPan.Transform("1234","cardnumber"))=="****","short malformed PAN is not exposed");
            Check(new Redactor([],mode).Text("4111 1111 1111 1111")=="**** **** **** 1111","PAN mask irreversible "+mode);
            var reviewed=Review.SelectedText(sample,Review.TextFindings(sample,[],mode),new HashSet<int>(),mode);Check(!reviewed.Text.Contains("Иванов")&&reviewed.PolicyReport!.Status=="needsReview","text mode "+mode);
            Check(generator.Get("А.","NAME",true).Value is null&&generator.Get("42","DOB",false).Value is null,"short-value fallback");
        }
        const string name="Иванов Иван Иванович",email="qa551@example.invalid";
        string source=Make("shape.txt",name+"\n"+email+"\n"+email+"\npassword=secret-fixture-551\n4111 1111 1111 1111\n");
        var batch=Batch.Run([source],destination,new([],Header:false,RestorePassword:password,ProfileId:"format-first"));string path=Out(batch,".txt");
        string maskedText=File.ReadAllText(path);Check(!maskedText.Contains(name)&&!maskedText.Contains(email)&&!maskedText.Contains("secret-fixture")&&maskedText.Contains("**** **** **** 1111"),"file shapes plus protected values");
        string id=RestoreStore.Sessions().First().Id;var archive=RestoreStore.LoadArchive(id,password);
        Check(archive.Version==3&&archive.Aliases!.Count==2&&archive.Originals.Values.All(v=>v==name||v==email),"version 3 map contains only reversible values");
        var audit=RestoreInspection.Inspect(path,',',password,id);Check(audit.FormatMode&&!audit.Modified&&audit.HasWarnings&&audit.Entries!.Length==2&&audit.Known==3,"format map inspection");
        var selection=new RestoreSelection(id,audit.Baseline!,audit.Entries!.Where(e=>e.Found>0).Select(e=>e.Label).ToHashSet(),true);
        Refuse(()=>Restore.File(path,destination,',',password,audit.Fingerprint,selection:selection with{Reviewed=false}),"mandatory mapping review");
        var restored=Restore.File(path,destination,',',password,audit.Fingerprint,selection:selection);string restoredText=File.ReadAllText(restored.Path);
        Check(restoredText.Contains(name)&&restoredText.Split(email).Length==3&&!restoredText.Contains("secret-fixture")&&restoredText.Contains("**** **** **** 1111"),"reviewed exact restoration and no secret resurrection");
        var one=selection with{Labels=new HashSet<string>{audit.Entries!.First(e=>e.Original==name).Label}};var partial=Restore.File(path,destination,',',password,audit.Fingerprint,selection:one);Check(File.ReadAllText(partial.Path).Contains(name)&&!File.ReadAllText(partial.Path).Contains(email),"selective restoration");
        string alias=archive.Aliases!.Single(a=>archive.Originals[a.Key]==email).Value.Value;
        File.AppendAllText(path,"external edit "+alias+"\n");var changed=RestoreInspection.Inspect(path,',',password,id);Check(changed.Modified&&changed.Entries!.Single(e=>e.Original==email).Found==3,"modified file and extra occurrences");
        Refuse(()=>Restore.File(path,destination,',',password,audit.Fingerprint,selection:selection),"stale fingerprint");
        string missing=Make("shape-missing.txt",maskedText.Replace(alias,"different-value"));var lost=RestoreInspection.Inspect(missing,',',password,id);Check(lost.Missing.Any(m=>m.Count==2),"changed values not guessed");
        // JSON scalar numbers remain numbers, escaped synthetic strings remain valid JSON and restore their original type.
        string literal="alpha\\beta\"gamma";string json=JsonSerializer.Serialize(new Dictionary<string,object>{{"inn",7707083893L},{"email",email},{"custom",literal},{"narrative","prefix "+literal+" suffix"},{"cvv",537}});
        var jb=Batch.Run([Make("shape.json",json)],destination,new([literal],RestorePassword:password,ProfileId:"format-shape"));
        using(var d=JsonDocument.Parse(File.ReadAllText(Out(jb,".json"))))Check(d.RootElement.GetProperty("inn").ValueKind==JsonValueKind.Number&&d.RootElement.GetProperty("cvv").GetString()=="<REMOVED>","JSON number and irreversible CVV");
        string jid=RestoreStore.Sessions().First().Id;var ja=RestoreInspection.Inspect(Out(jb,".json"),',',password,jid);var js=new RestoreSelection(jid,ja.Baseline!,ja.Entries!.Select(e=>e.Label).ToHashSet(),true);
        var back=Restore.File(Out(jb,".json"),destination,',',password,ja.Fingerprint,selection:js);using(var d=JsonDocument.Parse(File.ReadAllText(back.Path)))Check(d.RootElement.GetProperty("inn").GetInt64()==7707083893L&&d.RootElement.GetProperty("custom").GetString()==literal&&d.RootElement.GetProperty("narrative").GetString()=="prefix "+literal+" suffix","JSON original numeric type and escapes restored");
        // CSV preserves encoding, delimiters, quotes and multiline content around ordinary replacements.
        string csv="email;note\r\n"+email+";\"line one\r\nline two\"\r\n";var cb=Batch.Run([Make("shape.csv",csv)],destination,new([], ';',true,password,ProfileId:"format-shape"));
        string cid=RestoreStore.Sessions().First().Id;var ca=RestoreInspection.Inspect(Out(cb,".csv"),';',password,cid);var cr=Restore.File(Out(cb,".csv"),destination,';',password,ca.Fingerprint,selection:new(cid,ca.Baseline!,ca.Entries!.Select(e=>e.Label).ToHashSet(),true));Check(File.ReadAllText(cr.Path)==csv,"CSV exact text recovery");
        // Old marker syntax remains supported; only known labels and IDs may be repaired.
        var legacy=Batch.Run([Make("marker.txt",email)],destination,new([],Header:false,RestorePassword:password));string lp=Out(legacy,".txt");
        string canonical=File.ReadAllText(lp);string altered=canonical.ToLowerInvariant().Replace("_"," _ ");File.WriteAllText(lp,altered);
        var la=RestoreInspection.Inspect(lp,',',password);Check(la.Known==1&&la.Repaired==1&&la.HasWarnings,"space/case marker repair audited");
        Check(File.ReadAllText(Restore.File(lp,destination,',',password,la.Fingerprint).Path)==email,"repair uses exact known map entry");
        File.WriteAllText(lp,canonical+" "+canonical);var extra=RestoreInspection.Inspect(lp,',',password);Check(extra.Added!.Single().Count==1&&extra.HasWarnings,"additional legacy markers are flagged");
        Check(File.Exists(Path.Combine(Path.GetDirectoryName(restored.Path)!,"restore-report.txt")),"restoration summary created");
        // XLSX numeric values and cell styles survive shape mode and restoration.
        string book=Path.Combine(root,"shape.xlsx");File.Copy(Path.Combine(SyntheticFixtures.Create(root),"book.xlsx"),book,true);
        using(var zip=ZipFile.Open(book,ZipArchiveMode.Update)){zip.GetEntry("xl/worksheets/sheet1.xml")!.Delete();using var s=zip.CreateEntry("xl/worksheets/sheet1.xml").Open();s.Write(Encoding.UTF8.GetBytes("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>inn</t></is></c></row><row r=\"2\"><c r=\"A2\"><v>7707083893</v></c></row></sheetData></worksheet>"));}
        var xb=Batch.Run([book],destination,new([],RestorePassword:password,ProfileId:"format-shape"));string xid=RestoreStore.Sessions().First().Id;var xa=RestoreInspection.Inspect(Out(xb,".xlsx"),',',password,xid);var xr=Restore.File(Out(xb,".xlsx"),destination,',',password,xa.Fingerprint,selection:new(xid,xa.Baseline!,xa.Entries!.Where(e=>e.Found>0).Select(e=>e.Label).ToHashSet(),true));
        using(var zip=ZipFile.OpenRead(xr.Path)){using var s=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();var xml=XDocument.Load(s);Check(xml.Descendants().Any(e=>e.Name.LocalName=="v"&&e.Value=="7707083893"),"XLSX numeric recovery");}
        // Word format escaping must not inject malformed XML.
        string word=Path.Combine(root,"shape.docx");File.Copy(Path.Combine(SyntheticFixtures.Create(root),"doc.docx"),word,true);
        var wb=Batch.Run([word],destination,new([],RestorePassword:password,ProfileId:"format-shape"));Check(File.Exists(Out(wb,".docx")),"Word format output");
        string wid=RestoreStore.Sessions().First().Id;var wa=RestoreInspection.Inspect(Out(wb,".docx"),',',password,wid);if(wa.Known>0)Check(File.Exists(Restore.File(Out(wb,".docx"),destination,',',password,wa.Fingerprint,selection:new(wid,wa.Baseline!,wa.Entries!.Where(e=>e.Found>0).Select(e=>e.Label).ToHashSet(),true)).Path),"Word shape recovery");
        string large=Path.Combine(root,"shape-large.log");byte[] record=Encoding.UTF8.GetBytes("contact "+email+" "+new string('x',4000)+"\r\n");
        using(var stream=File.Create(large))for(int i=0;i<4300;i++)stream.Write(record);
        var lb=Batch.Run([large],destination,new([],Header:false,RestorePassword:password,ProfileId:"format-shape"));string lid=RestoreStore.Sessions().First().Id;var li=RestoreInspection.Inspect(Out(lb,".log"),',',password,lid);
        Check(new FileInfo(large).Length>Redactor.MaxInputBytes&&li.Known==4300,"large streamed shape inspection");
        var lr=Restore.File(Out(lb,".log"),destination,',',password,li.Fingerprint,selection:new(lid,li.Baseline!,li.Entries!.Select(e=>e.Label).ToHashSet(),true));
        using(var a=File.OpenRead(large))using(var b=File.OpenRead(lr.Path))Check(SHA256.HashData(a).SequenceEqual(SHA256.HashData(b)),"large streamed shape recovery exact bytes");
        Console.WriteLine("PASS stage 4: shape/first-symbol modes, stability, fallbacks, PAN, v3 maps, reviewed selective recovery, typed JSON/XLSX, escaped values, CSV, Word and known marker repair");
    }
}

using LocalRedact;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

internal static class StageFiveTests
{
    private static void Check(bool value,string message){if(!value)throw new Exception("Stage5: "+message);}
    private static void Reject(Action operation,string message){try{operation();}catch(ProcessingException){return;}throw new Exception("Stage5 accepted: "+message);}
    internal static void Run(string root,string target)
    {
        var originalMaps=RestoreStore.Sessions().Select(s=>s.Id).ToHashSet();
        string folder=Directory.CreateDirectory(Path.Combine(root,"stage5")).FullName;
        string source=Path.Combine(folder,"source.csv");
        File.WriteAllText(source,"Band,Detail,Metric,Contact\r\n21,A,10,qa@synthetic.invalid\r\n24,B,20,qa@synthetic.invalid\r\n35,A,30,other@synthetic.invalid\r\n36,B,40,other@synthetic.invalid\r\n48,C,50,last@synthetic.invalid\r\n");
        var table=TableFiles.Read(source);var columns=new[]{new TableColumn(0,TableAction.NumberBand,10,Quasi:true),new TableColumn(1,Sensitive:true,Partition:2),new TableColumn(2,Partition:2,Measure:true),new TableColumn(3)};
        var options=new TableOptions("generalize",columns,K:2,L:2,Format:"json",RandomRows:false);
        var result=TableAnalysis.Prepare(table,options);
        Check(result.Report.Before.SmallRows==5&&result.Report.Transformed.SmallRows==1&&result.Report.Released.MinimumK==2&&result.Report.Released.MinimumL==2,"group k/l before/after");
        Check(result.Rows.Count==4&&result.Report.SuppressedRows==1&&result.Report.Released.MeetsSelectedThresholds,"whole group suppression");
        Check(result.Rows[0][0]=="[20; 30)"&&result.Rows[0][3]==result.Rows[1][3]&&!string.Join("|",result.Rows.SelectMany(r=>r)).Contains("synthetic.invalid"),"interval and stable automatic masking");
        Check(TableAnalysis.Stamp(result.Options)==result.Report.SettingsStamp&&TableAnalysis.Stamp(result.Options with{K=3})!=result.Report.SettingsStamp,"settings stamp");
        var output=TableExport.Save(source,target,null,result);var reread=TableFiles.Read(Path.Combine(output.Directory,"table.json"));
        Check(reread.Rows.Select(r=>string.Join("|",r)).SequenceEqual(result.Rows.Select(r=>string.Join("|",r))),"JSON string output");
        string report=File.ReadAllText(Path.Combine(output.Directory,"table-report.json"));Check(!report.Contains("synthetic.invalid")&&!report.Contains("qa@")&&report.Contains("requiredK"),"report has thresholds without original values");
        var noSuppression=TableAnalysis.Prepare(table,options with{Suppress=false});Check(noSuppression.Rows.Count==5&&!noSuppression.Report.Released.MeetsSelectedThresholds,"suppression off retains warnings");
        var empty=TableAnalysis.Prepare(table,options with{K=10});Check(empty.Rows.Count==0&&!empty.Report.Released.MeetsSelectedThresholds,"empty not anonymity success");
        Reject(()=>TableAnalysis.Prepare(table,options with{Columns=columns.Select(c=>c with{Quasi=false}).ToArray()}),"missing QI");
        Reject(()=>TableAnalysis.Prepare(table,options with{Columns=columns.Select(c=>c with{Sensitive=false}).ToArray()}),"l requires sensitive");
        Reject(()=>TableAnalysis.Prepare(table,options with{Columns=columns.Select(c=>c.Index==0?c with{Action=TableAction.Remove}:c).ToArray()}),"removed QI");
        Reject(()=>TableAnalysis.Prepare(table with{SourceRows=[]},options),"invalid table shape");
        Console.WriteLine("PASS stage5 exact QI groups, distinct nonmissing l, suppression, stable masks, settings and count-only reports");

        string General(string value,TableAction action,decimal parameter=10){var d=new TableData(["Band"],[[value],[value]],[2,3],"test",[]);return TableAnalysis.Prepare(d,new("generalize",[new(0,action,parameter,Quasi:true)],K:2,Format:"json",RandomRows:false)).Rows[0][0];}
        Check(General("-1",TableAction.NumberBand)=="[-10; 0)"&&General("30",TableAction.NumberBand)=="[30; 40)","negative and boundary buckets");
        Check(General("19.11.2026",TableAction.DateYear)=="2026"&&General("2026-11-19",TableAction.DateMonth)=="2026-11","date bins");
        Check(General("abcdef",TableAction.TextPrefix,2)=="ab…","text prefix");
        Check(General("not-a-date",TableAction.DateYear)=="<REMOVED>","parse failure constant");
        Check(General("qa@synthetic.invalid",TableAction.TextPrefix,2).StartsWith("<EMAIL_"),"direct ID overrides generalization");
        var secret=new TableData(["Band","CVV","Номер карты"],[["X","123","4111111111111111"],["X","456","4111111111111111"]],[2,3],"test",[]);
        var secured=TableAnalysis.Prepare(secret,new("generalize",[new(0,Quasi:true),new(1,TableAction.Pseudonym),new(2,TableAction.TextPrefix,6)],K:2,Format:"json"));
        Check(secured.Rows.All(r=>r[1]=="<REMOVED>"&&r[2]=="<REMOVED>"),"CVV/PAN protection floors");
        Reject(()=>TableAnalysis.Prepare(secret,new("aggregate",[new(0,Quasi:true),new(1,Measure:true),new(2)],K:2)),"secret aggregation measure");
        Console.WriteLine("PASS stage5 numeric/date/text generalization, failure constants, direct ID override and irreversible card/secret floors");

        var shuffled=TableAnalysis.Prepare(table,options with{Method="shuffle",Suppress=false,Columns=columns.Select(c=>c.Index is 1 or 2?c with{Shuffle=true}:c).ToArray()});
        var baseRows=noSuppression.Rows;Check(shuffled.Rows.Count==5&&shuffled.Report.ShuffledChangedRows==5,"joint derangement changes unique tuples");
        Check(shuffled.Rows.Select(r=>r[1]+"|"+r[2]).Order().SequenceEqual(baseRows.Select(r=>r[1]+"|"+r[2]).Order()),"tuple multiset preserved");
        Check(!shuffled.Rows.Where((r,i)=>r[1]==baseRows[i][1]&&r[2]==baseRows[i][2]).Any(),"no tuple stays at own position");
        Check(table.Rows[0][0]=="21"&&table.Rows[0][2]=="10","source data immutable");
        var aggregate=TableAnalysis.Prepare(table,options with{Method="aggregate"});
        Check(aggregate.Rows.Count==2&&aggregate.Rows[0].SequenceEqual(new[]{"[20; 30)","2","2","30","15"})&&aggregate.Rows[1][3]=="70","aggregate group sums/means");
        var sparse=table with{Rows=table.Rows.Select(r=>r.ToArray()).ToList()};sparse.Rows[0][2]="";
        var sparseResult=TableAnalysis.Prepare(sparse,options with{Method="aggregate"});Check(sparseResult.Rows[0][2]=="<k"&&sparseResult.Rows[0][3]==""&&sparseResult.Rows[0][4]=="","small numeric contributor set hides stats");
        var diverse=new TableData(["Band","Detail"],[["X",""],["X","<REMOVED>"]],[2,3],"t",[]);
        Check(TableAnalysis.Prepare(diverse,new("generalize",[new(0,Quasi:true),new(1,Sensitive:true)],K:2,L:2)).Rows.Count==0,"missing constants not diversity");
        Console.WriteLine("PASS stage5 joint tuple permutation, immutable source, aggregate counts/sums/means and small contributor suppression");

        foreach(string format in new[]{"csv","json","xlsx"}){
            string path=Path.Combine(folder,"roundtrip."+format);TableFiles.Write(path,["first","second"],[["line\r\nbreak","quotes \" & < >"],["кириллица🙂","_x0040_"]],format,';');
            var read=TableFiles.Read(path,';');Check(read.Rows.Count==2&&read.Rows[0][0]=="line\r\nbreak"&&read.Rows[0][1]=="quotes \" & < >"&&read.Rows[1][0]=="кириллица🙂"&&read.Rows[1][1]=="_x0040_",format+" codec roundtrip");
        }
        string bad=Path.Combine(folder,"bad.json");File.WriteAllText(bad,"[{\"a\":1,\"a\":2}]");Reject(()=>TableFiles.Read(bad),"JSON duplicate");File.WriteAllText(bad,"[{\"a\":{\"b\":1}}]");Reject(()=>TableFiles.Read(bad),"JSON nested");File.WriteAllText(bad,"[{\"a\":null,\"b\":true},{\"c\":12.5}]");Check(TableFiles.Read(bad).Headers.Length==3&&TableFiles.Read(bad).Rows[0][0]=="","JSON union/null");
        string xlsx=Path.Combine(folder,"formula.xlsx");TableFiles.Write(xlsx,["Band","Detail"],[["X","ok"],["X","ok"]],"xlsx",',');
        using(var zip=ZipFile.Open(xlsx,ZipArchiveMode.Update)){var entry=zip.GetEntry("xl/worksheets/sheet1.xml")!;XDocument xml;using(var s=entry.Open())xml=XDocument.Load(s);var cell=xml.Descendants().First(e=>(string?)e.Attribute("r")=="B3");cell.RemoveNodes();cell.SetAttributeValue("t",null);cell.Add(new XElement(cell.Name.Namespace+"f","'[outside.xlsx]Data'!A1"),new XElement(cell.Name.Namespace+"v","sensitive-cache"));entry.Delete();using var s2=zip.CreateEntry("xl/worksheets/sheet1.xml").Open();xml.Save(s2);}
        var formula=TableFiles.Read(xlsx);Check(formula.Rows[1][1]=="[НЕПРОВЕРЕНО]"&&formula.Warnings.Any(w=>w.Contains("строки: 3")),"XLSX unsupported row report and no cached value");
        var injection=new TableData(["Band","Detail"],[["X","=1+1"],["X","'=1+1"]],[2,3],"test",[]);
        var escaped=TableAnalysis.Prepare(injection,new("generalize",[new(0,Quasi:true),new(1,Sensitive:true)],K:2,L:2,Format:"csv"));Check(escaped.Rows.Count==0&&escaped.Report.Transformed.MinimumL==1,"CSV escape precedes l assessment");
        string encoded=Path.Combine(folder,"encoded.xlsx");TableFiles.Write(encoded,["Band","Detail"],[["X","qa@synthetic.invalid"],["X","qa@synthetic.invalid"]],"xlsx",',');
        using(var zip=ZipFile.Open(encoded,ZipArchiveMode.Update)){var e=zip.GetEntry("xl/worksheets/sheet1.xml")!;string text;using(var reader=new StreamReader(e.Open()))text=reader.ReadToEnd();e.Delete();using var writer=new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open());writer.Write(text.Replace("qa@synthetic.invalid","qa_x0040_synthetic.invalid"));}
        var decoded=TableFiles.Read(encoded);var decodedResult=TableAnalysis.Prepare(decoded,new("generalize",[new(0,Quasi:true),new(1)],K:2,Format:"json"));Check(decoded.Rows[0][1]=="qa@synthetic.invalid"&&!decodedResult.Rows[0][1].Contains("synthetic.invalid"),"Excel escapes decoded before detection");
        var collision=new TableData(["RecordCount","Detail"],[["X","a"],["X","b"]],[2,3],"test",[]);var unique=TableAnalysis.Prepare(collision,new("aggregate",[new(0,Quasi:true),new(1)],K:2));Check(unique.Headers.Distinct().Count()==unique.Headers.Length,"aggregate generated headers unique");
        var tooMany=new TableData(["Band"],Enumerable.Range(0,TableFiles.MaxRows+1).Select(_=>new[]{"X"}).ToList(),Enumerable.Range(1,TableFiles.MaxRows+1).ToArray(),"test",[]);Reject(()=>TableAnalysis.Prepare(tooMany,new("generalize",[new(0,Quasi:true)])),"bounded analytical rows");
        Console.WriteLine("PASS stage5 CSV/flat JSON/XLSX codecs, Unicode, formula-like CSV, unsupported XLSX cells and source row warnings");

        string second=Directory.CreateDirectory(Path.Combine(folder,"second-store")).FullName;
        var split=TableAnalysis.Prepare(table,options with{Method="decompose"});
        var parts=TableExport.Save(source,target,second,split);
        string part1=Path.Combine(parts.Directory,"part-1.json"),part2=Path.Combine(parts.SecondDirectory!,"part-2.json");
        var first=TableFiles.Read(part1);var latter=TableFiles.Read(part2);Check(first.Headers[0]=="__LR_ID"&&first.Rows.Select(r=>r[0]).Order().SequenceEqual(latter.Rows.Select(r=>r[0]).Order()),"shared random keys");
        Check(!Directory.EnumerateFiles(parts.Directory).Any(p=>Path.GetFileName(p).StartsWith("part-2")),"part2 not in first store");
        var combined=TableExport.Join(part2,part1,target,"json");var joined=TableFiles.Read(Path.Combine(combined.Directory,"recombined.json"));Check(joined.Headers.SequenceEqual(result.Headers)&&joined.Rows.Select(r=>string.Join("|",r)).Order().SequenceEqual(result.Rows.Select(r=>string.Join("|",r)).Order()),"join processed data only");
        Reject(()=>TableExport.Save(source,target,target,split),"same decomposition folder");string nested=Directory.CreateDirectory(Path.Combine(target,"nested")).FullName;Reject(()=>TableExport.Save(source,target,nested,split),"nested decomposition folder");
        string symlink=Path.Combine(folder,"alias");Directory.CreateSymbolicLink(symlink,target);Reject(()=>TableExport.Save(source,target,symlink,split),"alias decomposition folder");
        latter.Rows[0][0]=latter.Rows[1][0];string damaged=Path.Combine(folder,"damaged.json");TableFiles.Write(damaged,latter.Headers,latter.Rows,"json",',');Reject(()=>TableExport.Join(part1,damaged,target,"json"),"duplicate join key");
        latter.Rows.RemoveAt(0);TableFiles.Write(damaged,latter.Headers,latter.Rows,"json",',');Reject(()=>TableExport.Join(part1,damaged,target,"json"),"missing join key");
        var beforeFiles=Directory.GetFileSystemEntries(target).ToHashSet();var beforeSecond=Directory.GetFileSystemEntries(second).ToHashSet();using(var cancel=new CancellationTokenSource()){var work=new WorkControl(cancel.Token,p=>{if(p.Stage.StartsWith("Завершение"))cancel.Cancel();});try{TableExport.Save(source,target,second,split,work);throw new Exception("cancel ignored");}catch(OperationCanceledException){} }
        Check(beforeFiles.SetEquals(Directory.GetFileSystemEntries(target))&&beforeSecond.SetEquals(Directory.GetFileSystemEntries(second)),"cancel cleans both stores");
        File.AppendAllText(source,"49,D,60,new@synthetic.invalid\r\n");Reject(()=>TableExport.Save(source,target,null,result),"stale preview source");
        Check(beforeFiles.SetEquals(Directory.GetFileSystemEntries(target)),"stale source no artifacts");
        Check(originalMaps.SetEquals(RestoreStore.Sessions().Select(s=>s.Id)),"table operations create no restoration maps");
        Console.WriteLine("PASS stage5 separate stores, symlink/nested rejection, keyed recombination, tampered keys, stale preview and cancellation cleanup");
    }
}

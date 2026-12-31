using System.Text.RegularExpressions;

namespace LocalRedact;

public sealed record MissingMarker(string Label,int Count,string Context);
public sealed record ExtraMarker(string Label,int Count);
public sealed record RestoreEntry(string Label,string Replacement,string Original,int Found,int Expected,string Context);
public sealed record RestoreAudit(string Fingerprint,string BatchId,string? Baseline,string[] Baselines,int Known,string[] Unknown,string[] Damaged,MissingMarker[] Missing,bool ForeignBatches,bool BaselineRequired,bool LegacyMap,
    bool FormatMode=false,bool Modified=false,int Repaired=0,RestoreEntry[]? Entries=null,ExtraMarker[]? Added=null)
{
    public bool MayRestore=>Known>0&&!ForeignBatches&&!BaselineRequired;
    public bool HasWarnings=>(Added?.Length??0)>0||FormatMode||Repaired>0||Unknown.Length>0||Damaged.Length>0||Missing.Length>0||LegacyMap;
}
public static class RestoreInspection
{
    private static readonly Regex Loose=Redactor.Pattern(@"(?<![\p{L}\p{N}_])(?:[<＜\[][ \t]*)?(?:"+string.Join('|',PolicyCatalog.Document.Categories.SelectMany(c=>c.Kinds).Distinct())+@")_[0-9][^>＞\]\r\n]{0,150}[>＞\]]?");
    public static RestoreAudit Inspect(string source,char delimiter,string password,string? selectedId=null,string? baseline=null,WorkControl? control=null)
    {
        RestoreStore.ValidatePassword(password);string extension=Path.GetExtension(source).ToLowerInvariant();
        if(!Restore.Extensions.Contains(extension))throw new ProcessingException("Выберите TXT, LOG, CSV, JSON, DOCX или XLSX.");
        RestoreArchive? selected=selectedId is null?null:RestoreStore.LoadArchive(selectedId,password);
        bool format=selected?.Aliases?.Count>0;var scoped=selected?.Aliases;
        if(format&&baseline is not null) {var f=selected!.Files.FirstOrDefault(f=>f.Path==baseline)??throw new ProcessingException("Исходный файл отсутствует в карте.");scoped=scoped!.Where(a=>f.Counts.ContainsKey(a.Key)).ToDictionary();}
        var matcher=format?new AliasMatcher(scoped!):null;var aliasCounts=new Dictionary<string,int>(StringComparer.Ordinal);
        var samples=new Dictionary<string,string>(StringComparer.Ordinal);var counts=new Dictionary<string,int>(StringComparer.Ordinal);var batches=new HashSet<string>(StringComparer.Ordinal);var damaged=new HashSet<string>(StringComparer.Ordinal);int repaired=0;var repairs=new Dictionary<string,int>(StringComparer.Ordinal);
        var inspector=new LabelRestorer(_=>[]){Control=control,InspectOnly=true,Inspect=text=>{
            var complete=LabelRestorer.Recognize(text);
            foreach(var m in complete){counts[m.Canonical]=counts.GetValueOrDefault(m.Canonical)+1;batches.Add(m.Id);if(m.Repaired)repairs[m.Canonical]=repairs.GetValueOrDefault(m.Canonical)+1;}
            int index=0;foreach(Match m in Loose.Matches(text)){while(index<complete.Length&&complete[index].Start+complete[index].Length<=m.Index)index++;if(index<complete.Length&&complete[index].Start<m.Index+m.Length)continue;damaged.Add(m.Value);}
            if(matcher is not null)foreach(var m in matcher.Find(text)){aliasCounts[m.Label]=aliasCounts.GetValueOrDefault(m.Label)+1;if(samples.Count<2000)samples.TryAdd(m.Label,Review.ContextSample(text,m.Start,m.Length));}
        }};
        string fingerprint;
        if(Streaming.IsText(extension)){var parser=new CsvRecordTransformer(delimiter,false);fingerprint=Streaming.Records(source,extension==".csv",control,"Проверка замен",(value,_)=>{if(extension==".csv")parser.Transform(value,(text,_)=>inspector.Text(text));else inspector.Text(value);}).Fingerprint;}
        else {control?.Report("Чтение документа и проверка замен",force:true);var bytes=TextFormats.ReadLimited(source);fingerprint=Review.Fingerprint(bytes);if(extension==".json")TextFormats.RestoreJson(TextInput.Decode(bytes).Text,inspector);else Office.Restore(bytes,extension==".docx",inspector);}
        control?.Check();string id=selectedId??(batches.Count==1?batches.Single():throw new ProcessingException(batches.Count==0?"Целые метки не найдены. Для замены формы выберите карту запуска вручную.":"В файле метки нескольких запусков. Выберите карту для проверки."));
        var archive=selected??RestoreStore.LoadArchive(id,password);var seen=new Dictionary<string,int>(aliasCounts,StringComparer.Ordinal);var unknown=new List<string>();
        foreach(var (token,count) in counts){var m=LabelRestorer.Token.Match(token);string name=m.Groups[1].Value;if(m.Groups[2].Value==id&&archive.Originals.ContainsKey(name)){seen[name]=seen.GetValueOrDefault(name)+count;repaired+=repairs.GetValueOrDefault(token);}else unknown.Add(token);}
        RestoreManifest? manifest=null;
        if(baseline is not null)manifest=archive.Files.FirstOrDefault(f=>f.Path==baseline)??throw new ProcessingException("Выбранный исходный файл отсутствует в карте.");
        else if(archive.Files.Count==1)manifest=archive.Files[0];
        else if(!format){var ranked=archive.Files.Select(f=>(File:f,Score:seen.Sum(v=>Math.Min(v.Value,f.Counts.GetValueOrDefault(v.Key))))).OrderByDescending(v=>v.Score).ToArray();if(ranked.Length>1&&ranked[0].Score>ranked[1].Score&&ranked[0].Score>0)manifest=ranked[0].File;}
        var missing=manifest?.Counts.Where(v=>v.Value>seen.GetValueOrDefault(v.Key)).Select(v=>new MissingMarker(v.Key,v.Value-seen.GetValueOrDefault(v.Key),manifest.Contexts.GetValueOrDefault(v.Key,""))).OrderBy(v=>v.Label,StringComparer.Ordinal).ToArray()??[];
        var entries=format&&manifest is not null?manifest.Counts.Select(v=>new RestoreEntry(v.Key,archive.Aliases!.GetValueOrDefault(v.Key)?.Value??"<"+v.Key+"_"+id+">",archive.Originals[v.Key],seen.GetValueOrDefault(v.Key),v.Value,samples.GetValueOrDefault(v.Key,"") )).ToArray():[];
        var added=manifest is null?[]:seen.Where(v=>v.Value>manifest.Counts.GetValueOrDefault(v.Key)).Select(v=>new ExtraMarker(v.Key,v.Value-manifest.Counts.GetValueOrDefault(v.Key))).ToArray();
        return new(fingerprint,id,manifest?.Path,archive.Files.Select(f=>f.Path).ToArray(),seen.Values.Sum(),unknown.Order(StringComparer.Ordinal).ToArray(),damaged.Order(StringComparer.Ordinal).ToArray(),missing,batches.Any(b=>b!=id),archive.Files.Count>0&&manifest is null,archive.Files.Count==0,format,format&&manifest?.Fingerprint!=fingerprint,repaired,entries,added);
    }
}

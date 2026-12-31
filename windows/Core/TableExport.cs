using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO.Compression;

namespace LocalRedact;

public static class TableExport
{
    private static void CheckOutput(string path){if(new FileInfo(path).Length>Redactor.MaxInputBytes)throw new ProcessingException("Табличный результат больше 16 МиБ. Уменьшите таблицу или смените формат.");if(Path.GetExtension(path)==".xlsx"){using var zip=ZipFile.OpenRead(path);if(zip.Entries.Any(e=>e.Length>8*1024*1024)||zip.Entries.Sum(e=>e.Length)>32*1024*1024)throw new ProcessingException("XML результата XLSX превышает лимит 8 МиБ на часть / 32 МиБ суммарно. Уменьшите таблицу или выберите CSV/JSON.");}}
    private static string Resolve(string path) {var info=new DirectoryInfo(Path.GetFullPath(path));if(info.Parent is null)return info.FullName;var real=new DirectoryInfo(Path.Combine(Resolve(info.Parent.FullName),info.Name));return real.Attributes.HasFlag(FileAttributes.ReparsePoint)?real.ResolveLinkTarget(true)?.FullName??real.FullName:real.FullName;}
    private static bool Nested(string root,string path){var r=Path.GetRelativePath(root,path);return r=="."||!Path.IsPathRooted(r)&&r!=".."&&!r.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal);}
    public static TableExportResult Save(string source,string destination,string? secondDestination,PreparedTable prepared,WorkControl? control=null) {
        if(!Directory.Exists(destination))throw new ProcessingException("Выберите существующую папку результата.");
        bool split=prepared.SecondRows is not null;
        if(split){if(secondDestination is null||!Directory.Exists(secondDestination))throw new ProcessingException("Для декомпозиции выберите вторую папку.");var a=Resolve(destination);var b=Resolve(secondDestination);if(Nested(a,b)||Nested(b,a))throw new ProcessingException("Части должны храниться в разных папках, не вложенных друг в друга.");}
        using var sourceLock=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read);if(Convert.ToHexStringLower(SHA256.HashData(sourceLock))!=prepared.Report.InputFingerprint)throw new ProcessingException("Исходная таблица изменилась после просмотра. Загрузите её и выполните анализ повторно.");
        string id=Guid.NewGuid().ToString("N");string first=Path.Combine(destination,"LocalRedact-Table-"+id),stage=WorkFiles.Staging(first);string? second=split?Path.Combine(secondDestination!,"LocalRedact-Part2-"+id):null,stage2=null;bool published1=false,published2=false,complete=false;
        try {
            if(second is not null)stage2=WorkFiles.Staging(second);
            control?.Report("Сохранение табличного результата",force:true);string stem=split?"part-1":"table";TableFiles.Write(Path.Combine(stage,stem+"."+prepared.Options.Format),prepared.Headers,prepared.Rows,prepared.Options.Format,prepared.Options.Delimiter,control);
            if(split)TableFiles.Write(Path.Combine(stage2!,"part-2."+prepared.Options.Format),prepared.SecondHeaders!,prepared.SecondRows!,prepared.Options.Format,prepared.Options.Delimiter,control);
            CheckOutput(Path.Combine(stage,stem+"."+prepared.Options.Format));if(split)CheckOutput(Path.Combine(stage2!,"part-2."+prepared.Options.Format));
            string report=TableAnalysis.Describe(prepared.Report);File.WriteAllText(Path.Combine(stage,"table-report.txt"),report,new UTF8Encoding(true));File.WriteAllText(Path.Combine(stage,"table-report.json"),JsonSerializer.Serialize(prepared.Report,PolicyCatalog.JsonOptions),new UTF8Encoding(false));
            if(split)File.WriteAllText(Path.Combine(stage2!,"part-info.txt"),"Вторая часть декомпозиции. Объединяется с первой по __LR_ID. Совместный доступ восстанавливает связи. Карта исходных значений не создавалась.",new UTF8Encoding(true));
            control?.Report("Завершение табличной выгрузки",force:true);control?.Check();WorkFiles.Publish(stage,first);published1=true;
            if(split){control?.Check();WorkFiles.Publish(stage2!,second!);published2=true;}complete=true;return new(first,second,report);
        } finally {if(!complete){RestoreStore.DeleteDirectory(stage);if(stage2 is not null)RestoreStore.DeleteDirectory(stage2);if(published1)RestoreStore.DeleteDirectory(first);if(published2&&second is not null)RestoreStore.DeleteDirectory(second);}}
    }
    public static TableExportResult Join(string firstPath,string secondPath,string destination,string format,char delimiter=',',WorkControl? control=null) {
        if(!Directory.Exists(destination))throw new ProcessingException("Выберите папку для собранной таблицы.");
        var a=TableFiles.Read(firstPath,delimiter,control:control);var b=TableFiles.Read(secondPath,delimiter,control:control);
        if(a.Headers.Length<2||b.Headers.Length<2||a.Headers[0]!="__LR_ID"||b.Headers[0]!="__LR_ID")throw new ProcessingException("Нужны две части с техническим ключом __LR_ID.");
        var re=new Regex(@"^C([0-9]{3})__(.+)$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
        var cols=a.Headers.Skip(1).Select((h,i)=>(Header:h,Part:0,Index:i+1)).Concat(b.Headers.Skip(1).Select((h,i)=>(Header:h,Part:1,Index:i+1))).Select(c=>{var m=re.Match(c.Header);if(!m.Success)throw new ProcessingException("Схема колонок части изменена.");return(c.Part,c.Index,Order:int.Parse(m.Groups[1].Value),Name:m.Groups[2].Value);}).OrderBy(c=>c.Order).ToArray();
        if(cols.Any(c=>c.Order<1||c.Order>TableFiles.MaxColumns)||cols.Length>TableFiles.MaxColumns||cols.Select(c=>c.Order).Distinct().Count()!=cols.Length||cols.Select(c=>c.Name).Distinct(StringComparer.Ordinal).Count()!=cols.Length)throw new ProcessingException("Части содержат повторяющиеся колонки.");
        string? bundle=null;
        Dictionary<string,string[]> Rows(TableData table){var rows=new Dictionary<string,string[]>(StringComparer.Ordinal);foreach(var row in table.Rows){control?.Check();string id=row[0];if(!Regex.IsMatch(id,@"^[0-9a-f]{32}:[0-9a-f]{32}$",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)))throw new ProcessingException("Повреждён технический ключ записи.");bundle??=id[..32];if(id[..32]!=bundle||!rows.TryAdd(id,row))throw new ProcessingException("Части относятся к разным наборам или содержат повторяющиеся ключи.");}return rows;}
        var left=Rows(a);var right=Rows(b);if(left.Count!=right.Count||left.Keys.Any(k=>!right.ContainsKey(k)))throw new ProcessingException("Наборы ключей частей не совпадают. Пропущенные записи не угадываются.");
        if(left.Count==0)throw new ProcessingException("В частях нет записей для сборки.");
        var output=left.Keys.Order(StringComparer.Ordinal).Select(k=>cols.Select(c=>c.Part==0?left[k][c.Index]:right[k][c.Index]).ToArray()).ToList();string final=Path.Combine(destination,"LocalRedact-Recombined-"+Guid.NewGuid().ToString("N")),staging=WorkFiles.Staging(final);bool complete=false;
        try {TableFiles.Write(Path.Combine(staging,"recombined."+format),cols.Select(c=>c.Name).ToArray(),output,format,delimiter,control);CheckOutput(Path.Combine(staging,"recombined."+format));string report=$"Собрано обработанных записей: {output.Count}. Исходные скрытые значения не восстанавливались. Части соединены по ключу, но не криптографически аутентифицированы. После внешних правок и перед передачей выполните новую проверку риска на собранной таблице.";File.WriteAllText(Path.Combine(staging,"recombine-report.txt"),report,new UTF8Encoding(true));control?.Check();WorkFiles.Publish(staging,final);complete=true;return new(final,null,report);}finally{if(!complete)RestoreStore.DeleteDirectory(staging);}
    }
}

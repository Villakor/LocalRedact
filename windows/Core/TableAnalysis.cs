using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalRedact;

public enum TableAction { Auto,Remove,Pseudonym,NumberBand,DateYear,DateMonth,TextPrefix }
public sealed record TableColumn(int Index,TableAction Action=TableAction.Auto,decimal Parameter=10,bool Quasi=false,bool Sensitive=false,bool Shuffle=false,int Partition=1,bool Measure=false);
public sealed record TableOptions(string Method,TableColumn[] Columns,int K=5,int L=1,bool Suppress=true,bool RandomRows=true,string Format="xlsx",char Delimiter=',',string NumberCulture="ru-RU",string ProfileId=PolicyCatalog.BasicProfileId,string[]? Dictionary=null,FragmentSettings? Fragments=null);
public sealed record RiskGroup(int Size,int MinimumDistinctSensitive,int[] ExampleRows);
public sealed record TableRisk(int Rows,int Classes,int MinimumK,int? MinimumL,int SmallGroups,int SmallRows,int LowDiversityGroups,int LowDiversityRows,int[] ExampleRiskRows,bool MeetsSelectedThresholds);
public sealed record TableMethodReport(string EngineVersion,string Method,string InputFingerprint,string SettingsStamp,int InputRows,int OutputRows,int SuppressedRows,int GeneralizationFailures,int ShuffledChangedRows,TableRisk Before,TableRisk Transformed,TableRisk Released,int[] QuasiColumns,int[] SensitiveColumns,int[] UncheckedColumns,string[] Warnings,string Scope,int RequiredK,int RequiredL,bool SuppressionEnabled,bool RowOrderRandomized,TableColumn[] ColumnRules);
public sealed record PreparedTable(string[] Headers,List<string[]> Rows,string[]? SecondHeaders,List<string[]>? SecondRows,TableOptions Options,TableMethodReport Report);
public sealed record TableExportResult(string Directory,string? SecondDirectory,string Report);

public static class TableAnalysis
{
    private static readonly HashSet<string> DirectKinds=["NAME","EMAIL","PHONE","INN","SNILS","PASSPORT","CARD","BANKACCOUNT","IP","MAC","URL","DOMAIN","OGRN","KPP","OKPO","SWIFT","LEI","GIIN","TAXID","BIK","SESSION","DEVICE","HOST","DB","CUSTOM"];
    public static string Stamp(TableOptions options)=>Review.Fingerprint(JsonSerializer.SerializeToUtf8Bytes(options,PolicyCatalog.JsonOptions));
    private static string Key(string[] row,IEnumerable<int> columns)=>string.Concat(columns.Select(i=>row[i].Length.ToString(CultureInfo.InvariantCulture)+":"+row[i]));
    private static bool Missing(string value)=>string.IsNullOrWhiteSpace(value)||value is "<REMOVED>" or "[НЕПРОВЕРЕНО]"||value.All(c=>c=='*');
    private static List<List<int>> Groups(IReadOnlyList<string[]> rows,int[] quasi) {var groups=new Dictionary<string,List<int>>(StringComparer.Ordinal);for(int i=0;i<rows.Count;i++){string key=Key(rows[i],quasi);if(!groups.TryGetValue(key,out var g))groups[key]=g=[];g.Add(i);}return groups.Values.ToList();}
    public static TableRisk Assess(IReadOnlyList<string[]> rows,int[] quasi,int[] sensitive,int k,int l,int[]? sourceRows=null,WorkControl? control=null) {
        if(quasi.Length==0)throw new ProcessingException("Выберите хотя бы одно поле сочетаний (QI) для проверки риска.");
        var groups=Groups(rows,quasi);int min=groups.Count==0?0:groups.Min(g=>g.Count),minL=int.MaxValue,small=0,smallRows=0,low=0,lowRows=0;var examples=new List<int>();
        foreach(var group in groups){control?.Check();int diversity=sensitive.Length==0?0:sensitive.Min(c=>group.Select(i=>rows[i][c]).Where(v=>!Missing(v)).Distinct(StringComparer.Ordinal).Count());if(sensitive.Length>0)minL=Math.Min(minL,diversity);bool a=group.Count<k,b=l>1&&diversity<l;if(a){small++;smallRows+=group.Count;}if(b){low++;lowRows+=group.Count;}if(a||b)foreach(int i in group)if(examples.Count<50)examples.Add(sourceRows is null?i+1:sourceRows[i]);}
        return new(rows.Count,groups.Count,min,sensitive.Length==0?null:minL==int.MaxValue?0:minL,small,smallRows,low,lowRows,examples.ToArray(),rows.Count>0&&small==0&&low==0);
    }
    private static void Shuffle<T>(IList<T> values){for(int i=values.Count-1;i>0;i--){int j=RandomNumberGenerator.GetInt32(i+1);(values[i],values[j])=(values[j],values[i]);}}
    private static string[] Headers(string[] input,Redactor redactor) {var used=new HashSet<string>(StringComparer.Ordinal);return input.Select((h,i)=>{string clean=redactor.Display(redactor.Transform(h));if(string.IsNullOrWhiteSpace(clean)||!used.Add(clean)){clean="Column "+(i+1);while(!used.Add(clean))clean+="_";}return clean;}).ToArray();}
    public static PreparedTable Prepare(TableData input,TableOptions requested,WorkControl? control=null) {
        var options=requested with {Columns=requested.Columns.Select(c=>c with{}).ToArray(),Dictionary=(requested.Dictionary??[]).ToArray(),Fragments=FragmentCatalog.Snapshot(requested.Fragments)};
        _=PolicyCatalog.GetProfile(options.ProfileId);Redactor.ValidateDictionary(options.Dictionary!);
        if(options.Method is not ("generalize" or "shuffle" or "decompose" or "aggregate")||options.Format is not ("csv" or "json" or "xlsx")||options.NumberCulture is not ("ru-RU" or "invariant")||options.Delimiter is not (',' or ';' or '\t'))throw new ProcessingException("Некорректные настройки табличного режима.");
        if(input.Headers.Length==0||input.Headers.Length>TableFiles.MaxColumns||input.Rows.Count>TableFiles.MaxRows||(long)input.Headers.Length*input.Rows.Count>TableFiles.MaxCells||input.SourceRows.Length!=input.Rows.Count||input.Rows.Any(r=>r.Length!=input.Headers.Length))throw new ProcessingException("Некорректная структура или превышен лимит таблицы.");
        if(input.Rows.Count==0)throw new ProcessingException("В таблице нет непустых записей.");
        if(options.K<2||options.K>100||options.L<1||options.L>20)throw new ProcessingException("Размер группы k — от 2 до 100, разнообразие l — от 1 до 20.");
        if(options.Columns.Length!=input.Headers.Length||options.Columns.Select(c=>c.Index).Distinct().Count()!=options.Columns.Length||options.Columns.Any(c=>c.Index<0||c.Index>=input.Headers.Length||!Enum.IsDefined(c.Action)))throw new ProcessingException("Настройки колонок не соответствуют таблице.");
        var columns=options.Columns.OrderBy(c=>c.Index).ToArray();int[] quasi=columns.Where(c=>c.Quasi).Select(c=>c.Index).ToArray(),sensitive=columns.Where(c=>c.Sensitive).Select(c=>c.Index).ToArray();
        if(quasi.Length==0||quasi.Any(i=>columns[i].Action==TableAction.Remove)||sensitive.Any(i=>columns[i].Action==TableAction.Remove))throw new ProcessingException("Выберите поля сочетаний QI и не удаляйте участвующие в проверке колонки.");
        if(options.L>1&&sensitive.Length==0)throw new ProcessingException("Для проверки l выберите хотя бы одну чувствительную колонку.");
        if(columns.Any(c=>c.Action==TableAction.NumberBand&&c.Parameter<=0||c.Action==TableAction.TextPrefix&&(c.Parameter<0||c.Parameter>20||decimal.Truncate(c.Parameter)!=c.Parameter)||c.Partition is not (1 or 2)))throw new ProcessingException("Ширина интервала должна быть положительной, длина префикса — целой от 0 до 20, часть — 1 или 2.");
        if(options.Method=="shuffle"&&!columns.Any(c=>c.Shuffle&&c.Action!=TableAction.Remove))throw new ProcessingException("Выберите колонки для совместного перемешивания.");
        if(options.Method=="decompose"&&(!columns.Any(c=>c.Partition==1&&c.Action!=TableAction.Remove)||!columns.Any(c=>c.Partition==2&&c.Action!=TableAction.Remove)))throw new ProcessingException("В каждой из двух частей должна остаться хотя бы одна колонка.");
        if(columns.Any(c=>c.Measure&&c.Action is TableAction.Remove or TableAction.Pseudonym))throw new ProcessingException("Удалённая колонка или псевдоним не может быть числовым показателем.");
        var culture=options.NumberCulture=="invariant"?CultureInfo.InvariantCulture:CultureInfo.GetCultureInfo("ru-RU");
        control?.Report("Проверка исходных сочетаний",force:true);var before=Assess(input.Rows,quasi,sensitive,options.K,options.L,input.SourceRows,control);
        var redactor=new Redactor(options.Dictionary!,options.ProfileId,options.Fragments!){Control=control};var pseudo=new LabelSequence();var warnings=input.Warnings.ToList();int failures=0,blockedMeasures=0;
        var rows=new List<string[]>(input.Rows.Count);var metrics=new Dictionary<(int Row,int Column),decimal>();
        for(int r=0;r<input.Rows.Count;r++) {
            control?.Report("Обработка колонок",r,input.Rows.Count);var result=new string[input.Headers.Length];
            for(int c=0;c<result.Length;c++) {
                var plan=columns[c];string value=input.Rows[r][c];if(plan.Action==TableAction.Remove){result[c]="";continue;}if(string.IsNullOrWhiteSpace(value)){result[c]="";continue;}
                redactor.Location=$"Таблица · запись {input.SourceRows[r]}, колонка {c+1}";var found=redactor.CreatePlan(value,input.Headers[c]);foreach(var issue in found.FragmentScan?.Issues??[])redactor.Audit.AddUnverified(issue);
                var protection=found.Findings.Select(f=>f.Detection.Category.Protection).Aggregate((string?)null,PolicyCatalog.StrongerProtection);
                bool pan=found.Findings.Any(f=>f.Detection.Kind=="CARD"||f.Detection.Category.Id=="payment.pan");
                bool protectedValue=protection is not null||pan||found.Findings.Any(f=>f.Detection.Fragment is not null);
                bool direct=protectedValue||found.Findings.Any(f=>DirectKinds.Contains(f.Detection.Kind)||f.Detection.Category.Id=="person.name"||f.Detection.Category.Id.StartsWith("authentication.",StringComparison.Ordinal));
                if(plan.Measure) {if(direct)blockedMeasures++;else if(decimal.TryParse(value,NumberStyles.Number,culture,out decimal number))metrics[(r,c)]=number;}
                if(protectedValue){result[c]=protection=="clear"?"":"<REMOVED>";continue;}
                if(plan.Action==TableAction.Pseudonym){result[c]="<"+pseudo.Label(c+"|"+value,"VALUE",null,_=>false)+">";continue;}
                if(plan.Action==TableAction.Auto||direct){result[c]=redactor.Display(redactor.Transform(value,input.Headers[c]));continue;}
                try {
                    result[c]=plan.Action switch {
                        TableAction.NumberBand=>decimal.TryParse(value,NumberStyles.Number,culture,out decimal n)?Band(n,plan.Parameter):throw new FormatException(),
                        TableAction.DateYear=>Date(value).ToString("yyyy",CultureInfo.InvariantCulture),
                        TableAction.DateMonth=>Date(value).ToString("yyyy-MM",CultureInfo.InvariantCulture),
                        TableAction.TextPrefix=>Prefix(value,(int)plan.Parameter),
                        _=>throw new FormatException()
                    };
                }catch(Exception e)when(e is FormatException or OverflowException or ArgumentOutOfRangeException){result[c]="<REMOVED>";failures++;}
            }
            rows.Add(result);
        }
        if(blockedMeasures>0)throw new ProcessingException("В выбранном числовом показателе обнаружены идентификаторы или секреты. Уберите флажок показателя: эти значения нельзя использовать в суммах.");
        if(options.Format=="csv") {int escaped=0;foreach(var row in rows)for(int c=0;c<row.Length;c++){string safe=TableFiles.SafeCsv(row[c]);if(safe!=row[c])escaped++;row[c]=safe;}if(escaped>0)warnings.Add($"CSV: текстовые значения, похожие на формулы ({escaped}), снабжены апострофом до оценки групп; они не должны выполняться как формулы в Excel.");}
        int changed=0;if(options.Method=="shuffle"&&rows.Count==1)warnings.Add("Единственную запись перемешать нельзя.");
        if(options.Method=="shuffle"&&rows.Count>1) {
            int[] shuffled=columns.Where(c=>c.Shuffle&&c.Action!=TableAction.Remove).Select(c=>c.Index).ToArray();int[] order=Enumerable.Range(0,rows.Count).ToArray();Shuffle(order);
            var previous=rows.Select(row=>shuffled.Select(c=>row[c]).ToArray()).ToArray();
            for(int i=0;i<order.Length;i++){int to=order[i],from=order[(i+1)%order.Length];bool different=false;for(int j=0;j<shuffled.Length;j++){different|=rows[to][shuffled[j]]!=previous[from][j];rows[to][shuffled[j]]=previous[from][j];}if(different)changed++;}
            if(changed==0)warnings.Add("Перемешивание не изменило значений: выбранные наборы совпадают. Само по себе оно не подтверждает обезличивание.");
        }
        var transformed=Assess(rows,quasi,sensitive,options.K,options.L,input.SourceRows,control);
        var accepted=new List<int>();foreach(var group in Groups(rows,quasi)){control?.Check();int diversity=sensitive.Length==0?0:sensitive.Min(c=>group.Select(i=>rows[i][c]).Where(v=>!Missing(v)).Distinct(StringComparer.Ordinal).Count());bool reject=group.Count<options.K||options.L>1&&diversity<options.L;if(!reject||!options.Suppress)accepted.AddRange(group);}
        accepted.Sort();var releasedRows=accepted.Select(i=>rows[i]).ToList();var released=Assess(releasedRows,quasi,sensitive,options.K,options.L,accepted.Select(i=>input.SourceRows[i]).ToArray(),control);
        if(!options.Suppress&&(transformed.SmallRows>0||transformed.LowDiversityRows>0))warnings.Add("Исключение редких групп отключено: в результате остаются записи, не проходящие выбранные пороги.");
        if(accepted.Count==0)warnings.Add("Все записи исключены выбранными порогами; экспорт содержит только заголовки.");
        if(failures>0)warnings.Add($"Не удалось обобщить ячеек: {failures}. Они заменены константой; исходные значения не оставлены.");
        if(!options.RandomRows&&options.Method!="aggregate")warnings.Add("Исходный порядок принятых строк сохранён; он может облегчать сопоставление с другими данными.");
        int[] retained=columns.Where(c=>c.Action!=TableAction.Remove).Select(c=>c.Index).ToArray();if(retained.Length==0)throw new ProcessingException("Не осталось колонок для экспорта.");
        string[] safeHeaders=Headers(input.Headers,redactor);if(options.Format=="csv")safeHeaders=safeHeaders.Select(TableFiles.SafeCsv).ToArray();var usedHeaders=new HashSet<string>(StringComparer.Ordinal);for(int h=0;h<safeHeaders.Length;h++){while(!usedHeaders.Add(safeHeaders[h]))safeHeaders[h]+="_";}string[] outputHeaders=retained.Select(i=>safeHeaders[i]).ToArray();var outputRows=accepted.Select(i=>retained.Select(c=>rows[i][c]).ToArray()).ToList();string[]? secondHeaders=null;List<string[]>? secondRows=null;
        if(options.Method=="aggregate") {
            int[] measures=columns.Where(c=>c.Measure).Select(c=>c.Index).ToArray();outputHeaders=quasi.Select(i=>safeHeaders[i]).Concat(new[]{"RecordCount"}).Concat(measures.SelectMany(i=>new[]{"Column"+(i+1)+"_ValidCount","Column"+(i+1)+"_Sum","Column"+(i+1)+"_Mean"})).ToArray();outputRows=[];
            foreach(var group in Groups(releasedRows,quasi)) {
                var fields=quasi.Select(c=>releasedRows[group[0]][c]).ToList();fields.Add(group.Count.ToString(CultureInfo.InvariantCulture));
                foreach(int c in measures){decimal sum=0;int valid=0;try{foreach(int member in group)if(metrics.TryGetValue((accepted[member],c),out decimal n)){sum=checked(sum+n);valid++;}}catch(OverflowException){throw new ProcessingException("Переполнение числового показателя. Уменьшите объём/масштаб значений.");}fields.Add(valid<options.K?"<k":valid.ToString(CultureInfo.InvariantCulture));fields.Add(valid<options.K?"":sum.ToString(CultureInfo.InvariantCulture));fields.Add(valid<options.K?"":(sum/valid).ToString(CultureInfo.InvariantCulture));}outputRows.Add(fields.ToArray());
            }
            warnings.Add("Агрегация выдаёт только выбранные группировки, количества и показатели. Малые группы исключаются целиком, если включён этот режим; защита от сравнения нескольких выгрузок не реализована.");
        } else if(options.Method=="decompose") {
            string bundle=Guid.NewGuid().ToString("N");int[] a=retained.Where(i=>columns[i].Partition==1).ToArray(),b=retained.Where(i=>columns[i].Partition==2).ToArray();string[] ids=accepted.Select(_=>bundle+":"+Guid.NewGuid().ToString("N")).ToArray();
            outputHeaders=new[]{"__LR_ID"}.Concat(a.Select(i=>"C"+(i+1).ToString("D3")+"__"+safeHeaders[i])).ToArray();secondHeaders=new[]{"__LR_ID"}.Concat(b.Select(i=>"C"+(i+1).ToString("D3")+"__"+safeHeaders[i])).ToArray();
            outputRows=accepted.Select((row,j)=>new[]{ids[j]}.Concat(a.Select(i=>rows[row][i])).ToArray()).ToList();secondRows=accepted.Select((row,j)=>new[]{ids[j]}.Concat(b.Select(i=>rows[row][i])).ToArray()).ToList();Shuffle(outputRows);Shuffle(secondRows);
            warnings.Add("Части соединяются по случайному __LR_ID. Храните их с раздельным доступом; при объединении все оставшиеся связи восстанавливаются. Риск оценён для объединённых данных без технического ключа.");
        } else if(options.RandomRows)Shuffle(outputRows);
        var outputNames=new HashSet<string>(StringComparer.Ordinal);for(int i=0;i<outputHeaders.Length;i++){while(!outputNames.Add(outputHeaders[i]))outputHeaders[i]+="_";}
        if(outputHeaders.Length>TableFiles.MaxColumns||(long)outputHeaders.Length*outputRows.Count>TableFiles.MaxCells)throw new ProcessingException("Результат превышает 128 колонок или 500 000 ячеек. Выберите меньше группировок/показателей.");
        int[] uncheckedColumns=columns.Where(c=>c.Action!=TableAction.Remove&&!c.Quasi&&!c.Sensitive&&c.Action!=TableAction.Pseudonym).Select(c=>c.Index+1).ToArray();
        if(uncheckedColumns.Length>0)warnings.Add("Часть сохранённых колонок не участвует в проверке сочетаний QI или разнообразия. Оценка ограничена выбранными полями.");
        warnings.Add("Автопоиск и шаблоны применяются внутри каждой ячейки. Блоки между ячейками/строками не объединяются; свободный текст и неизвестные поля проверьте вручную.");
        warnings.Add("Табличные преобразования не создают карту восстановления. Псевдонимы и скрытые значения необратимы; сборка частей возвращает только обработанные данные.");
        warnings.AddRange(redactor.Audit.Snapshot().Unverified);
        var report=new TableMethodReport(PolicyCatalog.EngineVersion,options.Method,input.Fingerprint,Stamp(options),input.Rows.Count,outputRows.Count,input.Rows.Count-accepted.Count,failures,changed,before,transformed,released,quasi.Select(i=>i+1).ToArray(),sensitive.Select(i=>i+1).ToArray(),uncheckedColumns,warnings.Distinct().ToArray(),"Оценка k и l относится только к выбранным колонкам этой таблицы. Это не вероятность идентификации, не гарантия анонимности и не разрешение передачи внешнему сервису. Фоновые данные, порядок, свободный текст и совместное использование нескольких выгрузок могут раскрывать сведения.",options.K,options.L,options.Suppress,options.Method=="decompose"||options.Method!="aggregate"&&options.RandomRows,columns);
        return new(outputHeaders,outputRows,secondHeaders,secondRows,options,report);
    }
    private static string Band(decimal value,decimal width){decimal lower=checked(decimal.Floor(value/width)*width),upper=checked(lower+width);return "["+lower.ToString(CultureInfo.InvariantCulture)+"; "+upper.ToString(CultureInfo.InvariantCulture)+")";}
    private static DateTime Date(string value){if(DateTime.TryParseExact(value.Trim(),["yyyy-MM-dd","yyyy/MM/dd","dd.MM.yyyy","dd/MM/yyyy","dd-MM-yyyy","yyyy"],CultureInfo.InvariantCulture,DateTimeStyles.None,out var date))return date;throw new FormatException();}
    private static string Prefix(string value,int count){var runes=value.EnumerateRunes().ToArray();return string.Concat(runes.Take(count).Select(r=>r.ToString()))+(runes.Length>count?"…":"");}
    public static string Describe(TableMethodReport r) {
        string Risk(string title,TableRisk v)=>$"{title}: записей {v.Rows}, сочетаний {v.Classes}, минимальная группа {v.MinimumK}, минимальное разнообразие {(v.MinimumL?.ToString()??"не проверялось")}. В малых группах — {v.SmallRows}, при недостаточном разнообразии — {v.LowDiversityRows}.";
        return string.Join(Environment.NewLine,new[]{"Табличный режим — требуется ручная проверка","Метод: "+r.Method+" · k="+r.RequiredK+", l="+r.RequiredL,"Движок: "+r.EngineVersion,"Хеш настроек: "+r.SettingsStamp,$"Исходных строк: {r.InputRows}; выходных строк/групп: {r.OutputRows}; исключено исходных строк: {r.SuppressedRows}.",Risk("До обработки",r.Before),Risk("После преобразований до исключений",r.Transformed),Risk("Принятые записи",r.Released),"QI-колонки: "+string.Join(", ",r.QuasiColumns),"Чувствительные колонки для l: "+string.Join(", ",r.SensitiveColumns),"Первые исходные позиции риска до исключений: "+string.Join(", ",r.Transformed.ExampleRiskRows),r.Scope}.Concat(r.Warnings.Select(w=>"• "+w)));
    }
}

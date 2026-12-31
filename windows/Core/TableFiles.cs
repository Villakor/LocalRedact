using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using System.Text.RegularExpressions;

namespace LocalRedact;

public sealed record TableData(string[] Headers,List<string[]> Rows,int[] SourceRows,string Fingerprint,string[] Warnings);
public static class TableFiles
{
    public const int MaxRows=50000,MaxColumns=128,MaxCells=500000;
    public static TableData Read(string path,char delimiter=',',int sheet=1,WorkControl? control=null) {
        var bytes=TextFormats.ReadLimited(path);control?.Report("Чтение таблицы",force:true);
        var all=new List<(List<string> Cells,int Source)>();var warnings=new List<string>();
        string ext=Path.GetExtension(path).ToLowerInvariant();
        if(ext==".csv") {
            var text=TextInput.Decode(bytes).Text;TextFormats.CsvFields(text,delimiter,(row,col,_,value,_)=>{
                control?.Check();if(row>MaxRows||col>=MaxColumns)throw new ProcessingException("Табличный режим: до 50 000 строк и 128 колонок. Обычная потоковая обработка файлов доступна отдельно.");
                while(all.Count<=row)all.Add(([],all.Count+1));all[row].Cells.Add(value);
            });
        } else if(ext==".json") {
            try {using var doc=JsonDocument.Parse(TextInput.Decode(bytes).Text,new JsonDocumentOptions{MaxDepth=32});if(doc.RootElement.ValueKind!=JsonValueKind.Array)throw new ProcessingException("Нужен JSON-массив плоских объектов.");
                var headers=new List<string>();var records=new List<Dictionary<string,string>>();
                foreach(var row in doc.RootElement.EnumerateArray()) {control?.Check();if(row.ValueKind!=JsonValueKind.Object)throw new ProcessingException("Каждая запись JSON должна быть плоским объектом.");if(records.Count>=MaxRows)throw new ProcessingException("Табличный режим поддерживает до 50 000 записей.");var values=new Dictionary<string,string>(StringComparer.Ordinal);
                    foreach(var p in row.EnumerateObject()){if(p.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)throw new ProcessingException("Вложенные JSON-объекты для табличного режима нужно предварительно развернуть в колонки.");if(!values.TryAdd(p.Name,p.Value.ValueKind==JsonValueKind.String?p.Value.GetString()!:p.Value.ValueKind==JsonValueKind.Null?"":p.Value.GetRawText()))throw new ProcessingException("Повторяющийся ключ JSON.");if(!headers.Contains(p.Name,StringComparer.Ordinal))headers.Add(p.Name);if(headers.Count>MaxColumns)throw new ProcessingException("В таблице больше 128 колонок.");}records.Add(values);
                }
                all.Add((headers,0));for(int i=0;i<records.Count;i++)all.Add((headers.Select(h=>records[i].GetValueOrDefault(h,"")).ToList(),i+1));
            }catch(JsonException){throw new ProcessingException("Некорректная JSON-таблица.");}
        } else if(ext==".xlsx") {
            using var stream=new MemoryStream(bytes);using var zip=new ZipArchive(stream,ZipArchiveMode.Read);
            if(zip.Entries.Count>512)throw new ProcessingException("В книге больше 512 частей.");long total=0;
            XDocument Xml(string name){var entry=zip.GetEntry(name)??throw new ProcessingException("В книге отсутствует обязательная часть.");if(entry.Length>8*1024*1024||(total+=entry.Length)>32*1024*1024)throw new ProcessingException("XML книги превышает лимит 8 МиБ на часть или 32 МиБ суммарно.");using var s=entry.Open();using var reader=XmlReader.Create(s,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=8*1024*1024});return XDocument.Load(reader);}
            var book=Xml("xl/workbook.xml");var sheets=book.Descendants().Where(e=>e.Name.LocalName=="sheet").ToArray();if(sheet<1||sheet>sheets.Length)throw new ProcessingException("Выбранного листа нет в книге.");
            var rels=Xml("xl/_rels/workbook.xml.rels");string? id=sheets[sheet-1].Attributes().FirstOrDefault(a=>a.Name.LocalName=="id")?.Value;var link=rels.Descendants().FirstOrDefault(e=>e.Name.LocalName=="Relationship"&&(string?)e.Attribute("Id")==id);
            if(link is null||string.Equals((string?)link.Attribute("TargetMode"),"External",StringComparison.OrdinalIgnoreCase))throw new ProcessingException("Выбранный лист связан с внешним ресурсом.");
            string target=(string?)link.Attribute("Target")??"";var uri=new Uri(new Uri("https://local.invalid/xl/workbook.xml"),target);if(uri.Host!="local.invalid"||uri.Scheme!="https")throw new ProcessingException("Некорректная ссылка на лист.");
            string part=Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));var xml=Xml(part);if(xml.Root?.Name.LocalName!="worksheet")throw new ProcessingException("Выбранный тип листа не поддерживается.");
            string[] shared=zip.GetEntry("xl/sharedStrings.xml") is null?[]:Xml("xl/sharedStrings.xml").Descendants().Where(e=>e.Name.LocalName=="si").Select(e=>string.Concat(e.Descendants().Where(t=>t.Name.LocalName=="t").Select(t=>t.Value))).ToArray();
            if(sheets.Length>1)warnings.Add("Экспортируется только выбранный лист; остальные листы не переносятся.");
            int skipped=0;var skippedRows=new SortedSet<int>();
            foreach(var row in xml.Descendants().Where(e=>e.Name.LocalName=="sheetData").Elements().Where(e=>e.Name.LocalName=="row")) {
                control?.Check();if(all.Count>MaxRows)throw new ProcessingException("На выбранном листе больше 50 000 строк.");int source=int.TryParse((string?)row.Attribute("r"),out int n)?n:all.Count+1;var cells=new List<string>();
                foreach(var cell in row.Elements().Where(e=>e.Name.LocalName=="c")) {
                    string reference=(string?)cell.Attribute("r")??"";int index=0,pos=0;while(pos<reference.Length&&reference[pos] is >= 'A' and <= 'Z'){index=checked(index*26+reference[pos]-'A'+1);pos++;}index--;
                    if(index<0||index>=MaxColumns)throw new ProcessingException("На выбранном листе есть колонка за пределами 128.");while(cells.Count<=index)cells.Add("");
                    bool unsupported=cell.Elements().Any(e=>e.Name.LocalName is not ("v" or "is"))||cell.Descendants().Any(e=>e.Name.LocalName=="f");
                    var value=cell.Elements().FirstOrDefault(e=>e.Name.LocalName=="v");string type=(string?)cell.Attribute("t")??"n";
                    if(unsupported){cells[index]="[НЕПРОВЕРЕНО]";skipped++;if(skippedRows.Count<50)skippedRows.Add(source);continue;}
                    if(type=="s") {if(!int.TryParse(value?.Value,out int si)||si<0||si>=shared.Length)throw new ProcessingException("Некорректная общая строка XLSX.");cells[index]=ExcelDecode(shared[si]);}
                    else if(type=="inlineStr")cells[index]=ExcelDecode(string.Concat(cell.Descendants().Where(e=>e.Name.LocalName=="t").Select(e=>e.Value)));
                    else if(type is "n" or "str" or "b" or "d" or "e")cells[index]=value?.Value??"";
                    else {cells[index]="[НЕПРОВЕРЕНО]";skipped++;if(skippedRows.Count<50)skippedRows.Add(source);}
                }
                all.Add((cells,source));
            }
            if(skipped>0)warnings.Add($"Лист {sheet}: формулы/неподдержанные ячейки ({skipped}) не вычислялись и заменены отметкой. Первые строки: "+string.Join(", ",skippedRows));
            if(zip.Entries.Any(e=>e.FullName.Contains("externalLinks/",StringComparison.Ordinal)||e.FullName.Contains("embeddings/",StringComparison.Ordinal)||e.FullName.Contains("drawings/",StringComparison.Ordinal)))warnings.Add("В книге есть ссылки, вложения или графика. В табличный экспорт переносятся только поддержанные значения выбранного листа; исходная книга остаётся на месте.");
            warnings.Add("Оформление, формулы, комментарии, скрытые/служебные элементы исходной книги не копируются в аналитический экспорт.");
        } else throw new ProcessingException("Табличный режим поддерживает CSV с заголовками, JSON-массив объектов и XLSX.");
        if(all.Count==0||all[0].Cells.Count==0)throw new ProcessingException("Таблица пуста или отсутствуют заголовки.");
        int width=all.Max(r=>r.Cells.Count);if(width>MaxColumns||(long)(all.Count-1)*width>MaxCells)throw new ProcessingException("Табличный режим: до 500 000 ячеек, 50 000 строк и 128 колонок.");
        var names=Enumerable.Range(0,width).Select(i=>i<all[0].Cells.Count&&!string.IsNullOrWhiteSpace(all[0].Cells[i])?all[0].Cells[i]:"Column "+(i+1)).ToArray();
        if(names.Distinct(StringComparer.Ordinal).Count()!=names.Length)throw new ProcessingException("Названия колонок должны различаться. Исправьте повторяющиеся заголовки.");
        var nonempty=all.Skip(1).Where(r=>r.Cells.Any(v=>!string.IsNullOrWhiteSpace(v))).ToArray();if(nonempty.Length!=all.Count-1)warnings.Add("Полностью пустые записи исключены из анализа.");
        return new(names,nonempty.Select(r=>Enumerable.Range(0,width).Select(i=>i<r.Cells.Count?r.Cells[i]:"").ToArray()).ToList(),nonempty.Select(r=>r.Source).ToArray(),Review.Fingerprint(bytes),warnings.ToArray());
    }
    private static string ExcelDecode(string value)=>Regex.Replace(value,@"_x([0-9A-Fa-f]{4})_",m=>((char)int.Parse(m.Groups[1].Value,NumberStyles.HexNumber,CultureInfo.InvariantCulture)).ToString(),RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
    private static string ExcelEncode(string value)=>Regex.Replace(value,@"_x[0-9A-Fa-f]{4}_",m=>"_x005F_"+m.Value[1..],RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
    internal static string SafeCsv(string value) {string trim=value.TrimStart();return trim.Length>0&&(trim[0] is '=' or '+' or '-' or '@')&&!decimal.TryParse(trim,NumberStyles.Float,CultureInfo.InvariantCulture,out _)?"'"+value:value;}
    public static void Write(string path,string[] headers,IReadOnlyList<string[]> rows,string format,char delimiter,WorkControl? control=null) {
        if(format=="json") {using var s=File.Create(path);using var writer=new Utf8JsonWriter(s,new JsonWriterOptions{Indented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)});writer.WriteStartArray();foreach(var row in rows){control?.Check();writer.WriteStartObject();for(int i=0;i<headers.Length;i++)writer.WriteString(headers[i],row[i]);writer.WriteEndObject();}writer.WriteEndArray();return;}
        if(format=="csv") {using var writer=new StreamWriter(path,false,new UTF8Encoding(true));void Record(string[] row){for(int i=0;i<row.Length;i++){if(i>0)writer.Write(delimiter);string value=SafeCsv(row[i]);if(value.Contains(delimiter)||value.Contains('"')||value.Any(Redactor.IsNewline))writer.Write('"'+value.Replace("\"","\"\"")+'"');else writer.Write(value);}writer.Write("\r\n");}Record(headers);foreach(var row in rows){control?.Check();Record(row);}return;}
        if(format!="xlsx")throw new ProcessingException("Выберите CSV, JSON или XLSX для результата.");
        using var file=File.Create(path);using var zip=new ZipArchive(file,ZipArchiveMode.Create);
        void Part(string name,string text){using var writer=new StreamWriter(zip.CreateEntry(name).Open(),new UTF8Encoding(false));writer.Write(text);}
        Part("[Content_Types].xml","<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
        Part("_rels/.rels","<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"r1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        Part("xl/workbook.xml","<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Data\" sheetId=\"1\" r:id=\"r1\"/></sheets></workbook>");
        Part("xl/_rels/workbook.xml.rels","<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"r1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
        using var stream=zip.CreateEntry("xl/worksheets/sheet1.xml").Open();using var xml=XmlWriter.Create(stream,new XmlWriterSettings{Encoding=new UTF8Encoding(false),CloseOutput=false,NewLineHandling=NewLineHandling.Entitize});const string ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        xml.WriteStartElement("worksheet",ns);xml.WriteStartElement("sheetData",ns);int record=0;
        foreach(var row in new[]{headers}.Concat(rows)){control?.Check();xml.WriteStartElement("row",ns);xml.WriteAttributeString("r",(++record).ToString(CultureInfo.InvariantCulture));for(int i=0;i<row.Length;i++){int n=i+1;string col="";while(n>0){n--;col=(char)('A'+n%26)+col;n/=26;}xml.WriteStartElement("c",ns);xml.WriteAttributeString("r",col+record);xml.WriteAttributeString("t","inlineStr");xml.WriteStartElement("is",ns);xml.WriteStartElement("t",ns);xml.WriteAttributeString("xml","space",null,"preserve");xml.WriteString(ExcelEncode(row[i]));xml.WriteEndElement();xml.WriteEndElement();xml.WriteEndElement();}xml.WriteEndElement();}xml.WriteEndElement();xml.WriteEndElement();xml.Flush();
    }
}

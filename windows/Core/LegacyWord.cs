using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using OpenMcdf;

namespace LocalRedact;

public static class LegacyWord
{
    private static readonly XNamespace WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    internal const string WordInstructions =
        "В настольном Microsoft Word выберите «Сохранить как», сохраните локальную копию в формате DOCX и обработайте её в LocalRedact.";

    public static FileResult Transform(byte[] input, Redactor redactor)
    {
        string text;
        try
        {
            using var container = RootStorage.Open(new MemoryStream(input, writable: false));
            var word = ReadStream(container, "WordDocument");
            var fibVersion = U16(word, 2);
            var flags = U16(word, 10);
            if (U16(word, 0) != 0xa5ec || fibVersion < 0xc1 || (flags & 0x8100) != 0)
                throw new ProcessingException("Поддерживаются DOC формата Word 97–2003 без шифрования. " + WordInstructions);
            var table = ReadStream(container, (flags & 0x0200) == 0 ? "0Table" : "1Table");
            text = Extract(word, table);
        }
        catch (Exception error) when (error is IOException or ArgumentException or OverflowException
                                     or KeyNotFoundException or NotSupportedException)
        {
            throw new ProcessingException("Не удалось извлечь текст DOC. " + WordInstructions);
        }
        redactor.Control?.Check();
        redactor.Context = EntityContext.FromTexts([text]);
        var cleaned = redactor.Plain(text);
        redactor.Plain(cleaned, verify: true);
        return new(BuildDocx(redactor.Display(cleaned)),
            Notes: ["Из DOC сохранён основной текст в новом DOCX. Оформление, колонтитулы, примечания, изображения и вложения не перенесены.",
                    WordInstructions]);
    }

    private static byte[] ReadStream(RootStorage storage, string name)
    {
        using var stream = storage.OpenStream(name);
        if (stream.Length > Redactor.MaxInputBytes)
            throw new ProcessingException("Внутренний поток DOC превышает допустимый размер.");
        var data = new byte[checked((int)stream.Length)];
        stream.ReadExactly(data);
        return data;
    }

    // MS-DOC §2.4.1. Resolve the main story through the CLX piece table.
    private static string Extract(byte[] word, byte[] table)
    {
        int fibWords = U16(word, 32);
        int lw = 34 + 2 * fibWords;
        int lwCount = U16(word, lw);
        if (lwCount < 4) throw new ProcessingException("В DOC отсутствует описание основного текста.");
        int mainLength = checked((int)U32(word, lw + 2 + 12));
        if (mainLength is < 1 or > Redactor.MaxInputBytes)
            throw new ProcessingException("Основной текст DOC отсутствует или превышает допустимый размер.");
        int pairs = lw + 2 + lwCount * 4;
        const int clxPair = 33;
        if (U16(word, pairs) <= clxPair) throw new ProcessingException("В DOC отсутствует таблица текста.");
        int start = checked((int)U32(word, pairs + 2 + clxPair * 8));
        int length = checked((int)U32(word, pairs + 6 + clxPair * 8));
        var clx = table.AsSpan(start, length);
        int cursor = 0;
        while (cursor < clx.Length && clx[cursor] == 1)
            cursor += 3 + U16(clx, cursor + 1);
        if (cursor >= clx.Length || clx[cursor] != 2) throw new ProcessingException("Некорректная таблица текста DOC.");
        int bytes = checked((int)U32(clx, cursor + 1));
        if (bytes < 16 || (bytes - 4) % 12 != 0) throw new ProcessingException("Некорректная таблица текста DOC.");
        var pieceTable = clx.Slice(cursor + 5, bytes);
        int pieces = (bytes - 4) / 12;
        if (U32(pieceTable, 0) != 0 || U32(pieceTable, pieces * 4) < mainLength)
            throw new ProcessingException("Таблица DOC не описывает основной текст целиком.");

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var singleByte = Encoding.GetEncoding(1252);
        var unicode = new UnicodeEncoding(false, false, true);
        var text = new StringBuilder(mainLength);
        for (int index = 0; index < pieces; index++)
        {
            int first = checked((int)U32(pieceTable, index * 4));
            int next = checked((int)U32(pieceTable, (index + 1) * 4));
            if (next < first) throw new ProcessingException("Некорректный диапазон текста DOC.");
            if (first >= mainLength) break;
            int size = Math.Min(next, mainLength) - first;
            uint compressedOffset = U32(pieceTable, (pieces + 1) * 4 + index * 8 + 2);
            int offset = (int)(compressedOffset & 0x3fffffffu);
            if ((compressedOffset & 0x40000000u) != 0)
                text.Append(singleByte.GetString(word, offset / 2, size));
            else
                text.Append(unicode.GetString(word, offset, checked(size * 2)));
        }
        if (text.Length != mainLength) throw new ProcessingException("Основной текст DOC извлечён не полностью.");
        return RemoveControlCodes(text.ToString());
    }

    private static ushort U16(ReadOnlySpan<byte> value, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(value.Slice(offset, 2));
    private static uint U32(ReadOnlySpan<byte> value, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(value.Slice(offset, 4));

    private static string RemoveControlCodes(string input)
    {
        var output = new StringBuilder(input.Length);
        var fields = new Stack<bool>();
        int hidden = 0;
        foreach (char value in input)
        {
            switch (value)
            {
                case '\x13': fields.Push(true); hidden++; break;
                case '\x14':
                    if (fields.TryPop(out bool instruction))
                    {
                        if (instruction) hidden--;
                        fields.Push(false);
                    }
                    break;
                case '\x15':
                    if (fields.TryPop(out bool pending) && pending) hidden--;
                    break;
                default:
                    if (hidden != 0) break;
                    if (value is '\r' or '\n' or '\x0b' or '\x0c' or '\x07') output.Append('\n');
                    else if (value == '\t' || (value >= ' ' && value is not ('\ufffe' or '\uffff'))) output.Append(value);
                    break;
            }
        }
        return output.ToString();
    }

    private static byte[] BuildDocx(string text)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            Add("[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>
                """);
            Add("_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>
                """);
            var w = WordNamespace;
            XElement Paragraph(string line)
            {
                var run = new XElement(w + "r");
                foreach (var (part, index) in line.Split('\t').Select((part, index) => (part, index)))
                {
                    if (index != 0) run.Add(new XElement(w + "tab"));
                    run.Add(new XElement(w + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), part));
                }
                return new XElement(w + "p", run);
            }
            var document = new XElement(w + "document", new XAttribute(XNamespace.Xmlns + "w", w),
                new XElement(w + "body", text.Split('\n').Select(Paragraph)));
            Add("word/document.xml", document.ToString(SaveOptions.DisableFormatting));

            void Add(string path, string xml)
            {
                using var stream = archive.CreateEntry(path).Open();
                stream.Write(Encoding.UTF8.GetBytes(xml));
            }
        }
        return output.ToArray();
    }
}

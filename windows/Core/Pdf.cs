using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace LocalRedact;

public static class Pdf
{
    private const string Library = "pdfium";
    private const int MaxOutputBytes = 96 * 1024 * 1024;
    private static readonly object PdfiumLock = new();
    private static bool initialized;

    public static FileResult Transform(byte[] input, Redactor redactor, PdfOcrSettings? ocr = null)
    {
        lock (PdfiumLock)
        {
            try
            {
                if (!initialized) { Init(); initialized = true; }
                return Process(input, redactor, ocr);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                throw new ProcessingException("Не удалось загрузить встроенный компонент PDF.");
            }
        }
    }

    private static FileResult Process(byte[] input, Redactor redactor, PdfOcrSettings? ocr)
    {
        using var source = new Document(input);
        int count = PageCount(source.Handle);
        if (count is < 1 or > 100) throw new ProcessingException("Поддерживаются PDF от 1 до 100 страниц.");
        var ocrPages = new List<int>();
        var issues = new List<string>();
        using var output = new RasterPdf(count);
        int masks = 0; bool maskRemainder = false;

        for (var pageIndex = 0; pageIndex < count; pageIndex++)
        {
            redactor.Location = $"PDF · страница {pageIndex + 1}";
            redactor.Control?.Report($"PDF · страница {pageIndex + 1} из {count}", force: true);
            var page = LoadPage(source.Handle, pageIndex);
            if (page == 0) throw new ProcessingException($"Не удалось открыть страницу PDF №{pageIndex + 1}.");
            try
            {
                var widthPt = PageWidth(page);
                var heightPt = PageHeight(page);
                if (!double.IsFinite(widthPt) || !double.IsFinite(heightPt) ||
                    widthPt is < 1 or > 2500 || heightPt is < 1 or > 2500)
                    throw new ProcessingException($"Неподдерживаемый размер страницы PDF №{pageIndex + 1}.");
                var scale = Math.Min(2.5, Math.Sqrt(9_900_000 / (widthPt * heightPt)));
                var width = (int)Math.Ceiling(widthPt * scale);
                var height = (int)Math.Ceiling(heightPt * scale);
                var textPage = LoadText(page);
                if (textPage == 0) throw new ProcessingException("Не удалось прочитать текст PDF.");
                try
                {
                    var charCount = TextCount(textPage);
                    if (charCount is < 0 or > 1_000_000)
                        throw new ProcessingException("Текстовый слой страницы PDF превышает допустимый размер.");
                    var text = new StringBuilder(charCount);
                    var nativeIndexes = new List<int>(charCount);
                    var uncertain = false;
                    for (int index = 0; index < charCount; index++)
                    {
                        var codepoint = TextUnicode(textPage, index);
                        if (codepoint == 0 || !Rune.TryCreate(codepoint, out var rune))
                        {
                            uncertain = true;
                            text.Append('\ufffd');
                            nativeIndexes.Add(index);
                            continue;
                        }
                        text.Append(rune.ToString());
                        for (int j = 0; j < rune.Utf16SequenceLength; j++) nativeIndexes.Add(index);
                    }
                    var original = text.ToString();
                    int objects = PageObjects(page);
                    bool hasText = !string.IsNullOrWhiteSpace(original);
                    bool needsOcr = (objects > 0 && !hasText) || uncertain ||
                        Enumerable.Range(0, Math.Max(0, objects)).Any(i => ContainsImage(PageObject(page, i), 0));
                    if (uncertain) issues.Add($"Страница {pageIndex + 1} содержит символы без текстового соответствия.");

                    var bitmap = BitmapCreate(width, height, 0);
                    if (bitmap == 0) throw new ProcessingException("Не удалось подготовить изображение PDF.");
                    try
                    {
                        BitmapFill(bitmap, 0, 0, width, height, 0xffffffff);
                        Render(bitmap, page, 0, 0, width, height, 0, 0);
                        if (maskRemainder) {
                            BitmapFill(bitmap, 0, 0, width, height, 0xff000000); int fullStride = BitmapStride(bitmap); var fullPixels = new byte[checked(fullStride * height)];
                            Marshal.Copy(BitmapBuffer(bitmap), fullPixels, 0, fullPixels.Length);
                            output.Add(pageIndex, widthPt, heightPt, width, height, fullStride, fullPixels); masks++;
                            issues.Add($"Страница {pageIndex + 1} скрыта целиком: ранее найден незакрытый конфиденциальный блок. Остаток PDF скрывается до конца файла; проверьте границы.");
                            continue;
                        }
                        foreach (var match in redactor.Ranges(original))
                        {
                            bool drew = false;
                            for (int pos = match.Start; pos < match.Start + match.Length; pos++)
                            {
                                if (char.IsWhiteSpace(original[pos])) continue;
                                if (pos > match.Start && nativeIndexes[pos] == nativeIndexes[pos - 1]) continue;
                                if (!Cover(textPage, nativeIndexes[pos], page, bitmap, width, height))
                                    throw new ProcessingException($"Не удалось надёжно определить маску на странице PDF №{pageIndex + 1}.");
                                drew = true;
                            }
                            if (drew) masks++;
                        }
                        int stride = BitmapStride(bitmap);
                        var pixels = new byte[checked(stride * height)];
                        Marshal.Copy(BitmapBuffer(bitmap), pixels, 0, pixels.Length);
                        if (needsOcr && !redactor.UnclosedFragmentDetected)
                        {
                            ocr ??= PdfOcrSettings.Bundled();
                            if (ocr is null && !hasText)
                                throw new ProcessingException($"Страница PDF №{pageIndex + 1} требует OCR. Не удалось загрузить встроенный компонент.");
                            PdfOcr.Recognition? recognition = null;
                            if (ocr is not null)
                            {
                                try { recognition = PdfOcr.Recognize(ocr, width, height, stride, pixels, redactor.Control?.Token ?? default); }
                                catch (ProcessingException) when (hasText) { }
                            }
                            if (recognition is null)
                                issues.Add($"На странице {pageIndex + 1} OCR недоступен. Графика требует ручной проверки.");
                            else
                            {
                                ocrPages.Add(pageIndex + 1);
                                if (recognition.IsEmpty)
                                {
                                    if (!hasText) throw new ProcessingException($"OCR не распознал текст на странице PDF №{pageIndex + 1}.");
                                    issues.Add($"OCR не распознал текст внутри графики на странице {pageIndex + 1}.");
                                }
                                else if (recognition.HasLowConfidence)
                                    issues.Add($"На странице {pageIndex + 1} есть фрагменты, распознанные OCR с низкой уверенностью.");

                                var found = PdfOcr.Matches(recognition, redactor);
                                foreach (var word in found)
                                {
                                    var x = Math.Max(0, word.X - 5);
                                    var y = Math.Max(0, word.Y - 5);
                                    var right = Math.Min(width, word.X + word.Width + 5);
                                    var bottom = Math.Min(height, word.Y + word.Height + 5);
                                    BitmapFill(bitmap, x, y, right - x, bottom - y, 0xff000000);
                                }
                                if (found.Count != 0 && !redactor.UnclosedFragmentDetected)
                                {
                                    masks += found.Count;
                                    Marshal.Copy(BitmapBuffer(bitmap), pixels, 0, pixels.Length);
                                    var verification = PdfOcr.Recognize(ocr!, width, height, stride, pixels, redactor.Control?.Token ?? default);
                                    if (PdfOcr.Matches(verification, redactor).Count != 0)
                                        throw new ProcessingException($"После OCR-замены на странице PDF №{pageIndex + 1} осталось совпадение.");
                                }
                            }
                        }
                        if (maskRemainder || redactor.UnclosedFragmentDetected) {
                            maskRemainder = true; BitmapFill(bitmap, 0, 0, width, height, 0xff000000);
                            Marshal.Copy(BitmapBuffer(bitmap), pixels, 0, pixels.Length); masks++;
                            issues.Add($"Страница {pageIndex + 1} скрыта целиком: ранее найден незакрытый конфиденциальный блок. Остаток PDF скрывается до конца файла; проверьте границы.");
                        }
                        output.Add(pageIndex, widthPt, heightPt, width, height, stride, pixels);
                    }
                    finally { BitmapDestroy(bitmap); }
                }
                finally { CloseText(textPage); }
            }
            finally { ClosePage(page); }
        }

        var bytes = output.Finish();
        using (var check = new Document(bytes))
        {
            if (PageCount(check.Handle) != count) throw new ProcessingException("Проверка структуры PDF не пройдена.");
            for (var i = 0; i < count; i++)
            {
                var page = LoadPage(check.Handle, i);
                if (page == 0) throw new ProcessingException("Проверка страницы PDF не пройдена.");
                try
                {
                    var text = LoadText(page);
                    if (text == 0) throw new ProcessingException("Проверка текстового слоя PDF не пройдена.");
                    try { if (TextCount(text) != 0) throw new ProcessingException("В выходном PDF остался текстовый слой."); }
                    finally { CloseText(text); }
                }
                finally { ClosePage(page); }
            }
        }
        redactor.Count("PDF", masks);
        var notes = new List<string> { "PDF сохранён как изображения страниц. Исходный текстовый слой, аннотации и вложения отсутствуют." };
        if (ocrPages.Count != 0) notes.Add("Локальный OCR использован на страницах " + string.Join(", ", ocrPages) + ".");
        return new(bytes, issues, notes);
    }

    private static bool Cover(nint text, int index, nint page, nint bitmap, int width, int height)
    {
        if (TextCharBox(text, index, out double left, out double right, out double bottom, out double top) == 0) return false;
        var corners = new[] { (left, bottom), (left, top), (right, bottom), (right, top) };
        var minX = width; var minY = height; var maxX = 0; var maxY = 0;
        foreach (var (x, y) in corners)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) ||
                PageToDevice(page, 0, 0, width, height, 0, x, y, out int px, out int py) == 0) return false;
            minX = Math.Min(minX, px); minY = Math.Min(minY, py);
            maxX = Math.Max(maxX, px); maxY = Math.Max(maxY, py);
        }
        var x0 = (int)Math.Clamp((long)minX - 4, 0, width);
        var y0 = (int)Math.Clamp((long)minY - 4, 0, height);
        var x1 = (int)Math.Clamp((long)maxX + 4, 0, width);
        var y1 = (int)Math.Clamp((long)maxY + 4, 0, height);
        if (x0 >= x1 || y0 >= y1) return false;
        BitmapFill(bitmap, x0, y0, x1 - x0, y1 - y0, 0xff000000);
        return true;
    }

    private static bool ContainsImage(nint item, int depth)
    {
        if (item == 0 || depth > 16) return true;
        return ObjectType(item) switch
        {
            3 => true,
            5 => Enumerable.Range(0, Math.Max(0, FormCount(item))).Any(i => ContainsImage(FormObject(item, i), depth + 1)),
            _ => false
        };
    }

    private sealed class Document : IDisposable
    {
        private readonly GCHandle pin;
        public nint Handle { get; }

        public Document(byte[] bytes)
        {
            pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                Handle = LoadMemory(pin.AddrOfPinnedObject(), (nuint)bytes.Length, 0);
                if (Handle == 0) throw new ProcessingException("PDF повреждён или защищён паролем.");
                if (SecurityRevision(Handle) >= 0)
                {
                    CloseDocument(Handle);
                    throw new ProcessingException("Поддерживаются PDF без шифрования.");
                }
            }
            catch { pin.Free(); throw; }
        }

        public void Dispose() { CloseDocument(Handle); pin.Free(); }
    }

    private sealed class RasterPdf : IDisposable
    {
        private readonly MemoryStream stream = new();
        private readonly long[] offsets;
        private readonly int count;

        public RasterPdf(int count)
        {
            this.count = count;
            offsets = new long[3 + count * 3];
            Write("%PDF-1.4\n");
            stream.Write([37, 0xe2, 0xe3, 0xcf, 0xd3, 10]);
            Begin(1); Write("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
            Begin(2);
            var kids = string.Join(" ", Enumerable.Range(0, count).Select(i => $"{3 + i * 3} 0 R"));
            Write($"<< /Type /Pages /Count {count} /Kids [{kids}] >>\nendobj\n");
        }

        public void Add(int index, double widthPt, double heightPt, int width, int height, int stride, byte[] pixels)
        {
            int page = 3 + index * 3;
            var w = widthPt.ToString("0.###", CultureInfo.InvariantCulture);
            var h = heightPt.ToString("0.###", CultureInfo.InvariantCulture);
            Begin(page);
            Write($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {w} {h}] /Resources << /XObject << /Im {page + 1} 0 R >> >> /Contents {page + 2} 0 R >>\nendobj\n");
            using var compressed = new MemoryStream();
            using (var deflate = new ZLibStream(compressed, CompressionLevel.Fastest, true))
            {
                var row = new byte[checked(width * 3)];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int source = y * stride + x * 4;
                        int destination = x * 3;
                        row[destination] = pixels[source + 2];
                        row[destination + 1] = pixels[source + 1];
                        row[destination + 2] = pixels[source];
                    }
                    deflate.Write(row);
                }
            }
            if (stream.Length + compressed.Length > MaxOutputBytes)
                throw new ProcessingException("Результат PDF превышает 96 МиБ.");
            Begin(page + 1);
            Write($"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /Length {compressed.Length} >>\nstream\n");
            compressed.Position = 0;
            compressed.CopyTo(stream);
            Write("\nendstream\nendobj\n");
            string paint = $"q {w} 0 0 {h} 0 0 cm /Im Do Q\n";
            Begin(page + 2);
            Write($"<< /Length {paint.Length} >>\nstream\n{paint}endstream\nendobj\n");
        }

        public byte[] Finish()
        {
            if (offsets.Skip(1).Any(offset => offset == 0)) throw new ProcessingException($"Записаны не все {count} страниц PDF.");
            long index = stream.Position;
            Write($"xref\n0 {offsets.Length}\n0000000000 65535 f \n");
            foreach (var offset in offsets.Skip(1)) Write($"{offset:0000000000} 00000 n \n");
            Write($"trailer\n<< /Size {offsets.Length} /Root 1 0 R >>\nstartxref\n{index}\n%%EOF\n");
            return stream.ToArray();
        }

        private void Begin(int id) { offsets[id] = stream.Position; Write($"{id} 0 obj\n"); }
        private void Write(string ascii) => stream.Write(Encoding.ASCII.GetBytes(ascii));
        public void Dispose() => stream.Dispose();
    }

    [DllImport(Library, EntryPoint = "FPDF_InitLibrary")] private static extern void Init();
    [DllImport(Library, EntryPoint = "FPDF_LoadMemDocument64")] private static extern nint LoadMemory(nint data, nuint length, nint password);
    [DllImport(Library, EntryPoint = "FPDF_CloseDocument")] private static extern void CloseDocument(nint document);
    [DllImport(Library, EntryPoint = "FPDF_GetSecurityHandlerRevision")] private static extern int SecurityRevision(nint document);
    [DllImport(Library, EntryPoint = "FPDF_GetPageCount")] private static extern int PageCount(nint document);
    [DllImport(Library, EntryPoint = "FPDF_LoadPage")] private static extern nint LoadPage(nint document, int page);
    [DllImport(Library, EntryPoint = "FPDF_ClosePage")] private static extern void ClosePage(nint page);
    [DllImport(Library, EntryPoint = "FPDF_GetPageWidth")] private static extern double PageWidth(nint page);
    [DllImport(Library, EntryPoint = "FPDF_GetPageHeight")] private static extern double PageHeight(nint page);
    [DllImport(Library, EntryPoint = "FPDFPage_CountObjects")] private static extern int PageObjects(nint page);
    [DllImport(Library, EntryPoint = "FPDFPage_GetObject")] private static extern nint PageObject(nint page, int index);
    [DllImport(Library, EntryPoint = "FPDFPageObj_GetType")] private static extern int ObjectType(nint pageObject);
    [DllImport(Library, EntryPoint = "FPDFFormObj_CountObjects")] private static extern int FormCount(nint pageObject);
    [DllImport(Library, EntryPoint = "FPDFFormObj_GetObject")] private static extern nint FormObject(nint pageObject, int index);
    [DllImport(Library, EntryPoint = "FPDFText_LoadPage")] private static extern nint LoadText(nint page);
    [DllImport(Library, EntryPoint = "FPDFText_ClosePage")] private static extern void CloseText(nint text);
    [DllImport(Library, EntryPoint = "FPDFText_CountChars")] private static extern int TextCount(nint text);
    [DllImport(Library, EntryPoint = "FPDFText_GetUnicode")] private static extern uint TextUnicode(nint text, int index);
    [DllImport(Library, EntryPoint = "FPDFText_GetCharBox")] private static extern int TextCharBox(nint text, int index, out double left, out double right, out double bottom, out double top);
    [DllImport(Library, EntryPoint = "FPDF_PageToDevice")] private static extern int PageToDevice(nint page, int x, int y, int width, int height, int rotate, double px, double py, out int dx, out int dy);
    [DllImport(Library, EntryPoint = "FPDFBitmap_Create")] private static extern nint BitmapCreate(int width, int height, int alpha);
    [DllImport(Library, EntryPoint = "FPDFBitmap_Destroy")] private static extern void BitmapDestroy(nint bitmap);
    [DllImport(Library, EntryPoint = "FPDFBitmap_FillRect")] private static extern int BitmapFill(nint bitmap, int left, int top, int width, int height, uint color);
    [DllImport(Library, EntryPoint = "FPDFBitmap_GetStride")] private static extern int BitmapStride(nint bitmap);
    [DllImport(Library, EntryPoint = "FPDFBitmap_GetBuffer")] private static extern nint BitmapBuffer(nint bitmap);
    [DllImport(Library, EntryPoint = "FPDF_RenderPageBitmap")] private static extern void Render(nint bitmap, nint page, int x, int y, int width, int height, int rotate, int flags);
}

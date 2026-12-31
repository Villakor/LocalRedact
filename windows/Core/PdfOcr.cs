using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace LocalRedact;

public sealed record PdfOcrSettings(string Executable, string DataDirectory)
{
    private static readonly Lazy<PdfOcrSettings?> Embedded = new(ExtractBundled);

    public static PdfOcrSettings? Bundled() => Embedded.Value;

    private static PdfOcrSettings? ExtractBundled()
    {
        using var payload = typeof(PdfOcrSettings).Assembly.GetManifestResourceStream("LocalRedact.Ocr.zip");
        if (payload is null) return null;

        string? directory = null;
        try
        {
            directory = Directory.CreateTempSubdirectory("LocalRedact-ocr-").FullName;
            using var archive = new ZipArchive(payload, ZipArchiveMode.Read);
            archive.ExtractToDirectory(directory);
            var executable = Path.Combine(directory, "tesseract.exe");
            var data = Path.Combine(directory, "tessdata");
            if (!File.Exists(executable) || !File.Exists(Path.Combine(data, "eng.traineddata"))
                || !File.Exists(Path.Combine(data, "rus.traineddata")))
            {
                DeleteDirectory(directory);
                return null;
            }
            AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteDirectory(directory);
            return new(executable, data);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (directory is not null) DeleteDirectory(directory);
            return null;
        }
    }

    private static void DeleteDirectory(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

internal static class PdfOcr
{
    internal sealed record Word(int X, int Y, int Width, int Height, double Confidence, string Text);
    internal sealed record Recognition(Word[][] Lines)
    {
        public bool IsEmpty => Lines.Length == 0;
        public bool HasLowConfidence => Lines.SelectMany(line => line).Any(word => word.Confidence < 55);
    }

    internal static Recognition Recognize(PdfOcrSettings settings, int width, int height, int stride, byte[] pixels, CancellationToken cancellationToken = default)
    {
        var response = ExternalTool.Run(settings.Executable,
            ["stdin", "stdout", "--tessdata-dir", settings.DataDirectory, "-l", "rus+eng", "--psm", "3",
             "-c", "tessedit_create_tsv=1"],
            Path.GetDirectoryName(settings.Executable)!, TimeSpan.FromSeconds(75), 2 * 1024 * 1024,
            "Не удалось выполнить локальное OCR.",
            (stream, cancellation) => WriteImage(stream, width, height, stride, pixels, cancellation),
            new Dictionary<string, string> { ["OMP_THREAD_LIMIT"] = "2" }, cancellationToken);
        return Parse(Encoding.UTF8.GetString(response), width, height);
    }

    private static async Task WriteImage(Stream stream, int width, int height, int stride, byte[] pixels,
                                         CancellationToken cancellation)
    {
        var header = Encoding.ASCII.GetBytes(FormattableString.Invariant($"P6\n{width} {height}\n255\n"));
        await stream.WriteAsync(header, cancellation).ConfigureAwait(false);
        var row = new byte[checked(width * 3)];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = y * stride + x * 4;
                row[x * 3] = pixels[offset + 2];
                row[x * 3 + 1] = pixels[offset + 1];
                row[x * 3 + 2] = pixels[offset];
            }
            await stream.WriteAsync(row, cancellation).ConfigureAwait(false);
        }
    }

    internal static Recognition Parse(string tsv, int width, int height)
    {
        const string heading = "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext";
        using var input = new StringReader(tsv);
        if (input.ReadLine()?.TrimStart('\ufeff') != heading) throw new ProcessingException("OCR вернул неожиданный формат.");
        var lines = new Dictionary<(int Page, int Block, int Paragraph, int Line), List<Word>>();
        while (input.ReadLine() is { } line)
        {
            if (!line.StartsWith("5\t", StringComparison.Ordinal)) continue;
            var columns = line.Split('\t', 12);
            if (columns.Length != 12 ||
                !int.TryParse(columns[1], out int page) || !int.TryParse(columns[2], out int block) ||
                !int.TryParse(columns[3], out int paragraph) || !int.TryParse(columns[4], out int row) ||
                !int.TryParse(columns[6], out int x) || !int.TryParse(columns[7], out int y) ||
                !int.TryParse(columns[8], out int w) || !int.TryParse(columns[9], out int h) ||
                !double.TryParse(columns[10], NumberStyles.Float, CultureInfo.InvariantCulture, out double confidence))
                throw new ProcessingException("OCR вернул некорректные координаты.");
            var text = columns[11].Trim();
            if (text.Length == 0) continue;
            if (x < 0 || y < 0 || w <= 0 || h <= 0 || (long)x + w > width || (long)y + h > height ||
                !double.IsFinite(confidence))
                throw new ProcessingException("Координаты OCR выходят за пределы страницы.");
            var key = (page, block, paragraph, row);
            if (!lines.TryGetValue(key, out var words)) lines.Add(key, words = []);
            words.Add(new(x, y, w, h, confidence, text));
        }
        return new(lines.Values.Select(words => words.ToArray()).ToArray());
    }

    internal static HashSet<Word> Matches(Recognition result, Redactor redactor)
    {
        var covered = new HashSet<Word>();
        foreach (var words in result.Lines)
        {
            AddMatches(words, compact: false);
            if (words.Any(word => Glue(word.Text))) AddMatches(words, compact: true);
        }
        return covered;

        static bool Glue(string value) => value is "@" or "." or ":";
        void AddMatches(Word[] words, bool compact)
        {
            var line = new StringBuilder();
            var offsets = new int[words.Length];
            for (var i = 0; i < words.Length; i++)
            {
                if (i > 0 && (!compact || !Glue(words[i - 1].Text) && !Glue(words[i].Text))) line.Append(' ');
                offsets[i] = line.Length;
                line.Append(words[i].Text);
            }
            var firstWord = 0;
            foreach (var (start, length) in redactor.Ranges(line.ToString()))
            {
                while (firstWord < words.Length && offsets[firstWord] + words[firstWord].Text.Length <= start)
                    firstWord++;
                for (var i = firstWord; i < words.Length && offsets[i] < start + length; i++)
                    covered.Add(words[i]);
            }
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;

namespace LocalRedact;

internal static class ExternalTool
{
    public static byte[] Run(string executable, IEnumerable<string> arguments, string workingDirectory,
                             TimeSpan timeout, int outputLimit, string failureMessage,
                             Func<Stream, CancellationToken, Task>? writeInput = null,
                             IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (key, value) in environment) info.Environment[key] = value;

        using var process = new Process { StartInfo = info };
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!process.Start()) throw new ProcessingException(failureMessage);
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new ProcessingException(failureMessage);
        }
        try
        {
            using var output = new MemoryStream();
            var feed = Feed();
            var read = Read();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timer.Token);
            var exit = process.WaitForExitAsync(timer.Token);
            Task.WhenAll(feed, read, errors, exit).WaitAsync(timer.Token).GetAwaiter().GetResult();
            if (process.ExitCode != 0) throw new ProcessingException(failureMessage);
            return output.ToArray();

            async Task Feed()
            {
                using var stream = process.StandardInput.BaseStream;
                if (writeInput is not null) await writeInput(stream, timer.Token).ConfigureAwait(false);
            }

            async Task Read()
            {
                var stream = process.StandardOutput.BaseStream;
                if (outputLimit == 0)
                {
                    await stream.CopyToAsync(Stream.Null, timer.Token).ConfigureAwait(false);
                    return;
                }
                byte[] buffer = new byte[16_384];
                while (true)
                {
                    var size = await stream.ReadAsync(buffer, timer.Token).ConfigureAwait(false);
                    if (size == 0) break;
                    if (output.Length + size > outputLimit)
                    {
                        timer.Cancel();
                        throw new ProcessingException(failureMessage);
                    }
                    output.Write(buffer, 0, size);
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProcessingException(failureMessage);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); process.WaitForExit(3000); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
        }
    }
}

using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Utils;

namespace SoundChanger.Infrastructure.YouTube;

public sealed class YtDlpResult(int exitCode, string standardOutput, string standardError)
{
    public int ExitCode { get; } = exitCode;
    public string StandardOutput { get; } = standardOutput;
    public string ErrorSummary { get; } = LogRedaction.Summarize(standardError);
}

public interface IYtDlpRunner
{
    Task<YtDlpResult> RunAsync(
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct,
        Action<string>? onProgressLine = null);
}

public sealed class YtDlpRunner(string ytDlpPath, ILogger logger) : IYtDlpRunner
{
    private const int MaxStdoutChars = 4 * 1024 * 1024; // -J --flat-playlist with --playlist-items 1:N is small
    private const int MaxProgressLineChars = 4096;
    private static readonly TimeSpan ExitWaitAfterKill = TimeSpan.FromSeconds(5);

    public async Task<YtDlpResult> RunAsync(
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct,
        Action<string>? onProgressLine = null)
    {
        ct.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo(ytDlpPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start yt-dlp.");
        var stdout = onProgressLine is null
            ? ProcessTree.DrainBoundedAsync(process.StandardOutput, MaxStdoutChars)
            : DrainWithProgressAsync(process.StandardOutput, MaxStdoutChars, onProgressLine);
        var stderr = onProgressLine is null
            ? ProcessTree.DrainBoundedAsync(process.StandardError)
            : DrainWithProgressAsync(process.StandardError, ProcessTree.MaxStderrCaptureChars, onProgressLine);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ProcessTree.TryKill(process);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(ExitWaitAfterKill)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                logger.LogWarning(
                    "yt-dlp (pid {Pid}) did not exit within {Timeout} after kill.",
                    process.Id,
                    ExitWaitAfterKill);
            }

            throw;
        }

        return new YtDlpResult(
            process.ExitCode,
            await stdout.ConfigureAwait(false),
            await stderr.ConfigureAwait(false));
    }

    private static async Task<string> DrainWithProgressAsync(
        StreamReader reader,
        int maxCapturedChars,
        Action<string> onProgressLine)
    {
        var chunk = new char[1024];
        var currentLine = new StringBuilder(256);
        var captured = new StringBuilder(Math.Min(maxCapturedChars, 1024));

        void FlushLine()
        {
            if (currentLine.Length == 0)
            {
                return;
            }

            var line = currentLine.ToString();
            currentLine.Clear();

            if (YtDlpProgressParser.IsProgressLine(line))
            {
                try
                {
                    onProgressLine(line);
                }
                catch
                {
                    // Progress listeners must never break stream draining.
                }

                return;
            }

            var remaining = maxCapturedChars - captured.Length;
            if (remaining <= 0)
            {
                return;
            }

            if (line.Length < remaining)
            {
                captured.Append(line).Append('\n');
            }
            else
            {
                captured.Append(line, 0, remaining);
            }
        }

        try
        {
            int read;
            while ((read = await reader.ReadAsync(chunk, 0, chunk.Length).ConfigureAwait(false)) > 0)
            {
                for (var i = 0; i < read; i++)
                {
                    var ch = chunk[i];
                    if (ch is '\r' or '\n')
                    {
                        FlushLine();
                    }
                    else if (currentLine.Length < MaxProgressLineChars)
                    {
                        currentLine.Append(ch);
                    }
                }
            }

            FlushLine();
        }
        catch
        {
            // Ignore stream teardown errors when process is terminated.
        }

        return captured.ToString();
    }
}

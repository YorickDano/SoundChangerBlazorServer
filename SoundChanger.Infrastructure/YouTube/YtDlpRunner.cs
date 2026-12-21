using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Utils;

namespace SoundChanger.Infrastructure.YouTube;

internal sealed record YtDlpResult(int ExitCode, string StandardOutput, string StandardError);

internal sealed class YtDlpRunner(string ytDlpPath, ILogger logger)
{
    private const int MaxStdoutChars = 4 * 1024 * 1024; // -J --flat-playlist with --playlist-items 1:N is small
    private static readonly TimeSpan ExitWaitAfterKill = TimeSpan.FromSeconds(5);

    public async Task<YtDlpResult> RunAsync(
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct)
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
        var stdout = ProcessTree.DrainBoundedAsync(process.StandardOutput, MaxStdoutChars);
        var stderr = ProcessTree.DrainBoundedAsync(process.StandardError);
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
}

using System.ComponentModel;
using System.Diagnostics;
using SoundChanger.Infrastructure.Options;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Non-blocking startup probe that verifies ffmpeg, ffprobe, and yt-dlp can be launched
/// via the configured <see cref="ExternalToolsOptions"/> or the system PATH.
/// </summary>
public static class ExternalToolsStartupCheck
{
    internal delegate Task<bool> AsyncToolProbe(
        string executable,
        string versionArgument,
        TimeSpan timeout,
        CancellationToken cancellationToken);

    internal static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(5);

    public static void StartBackgroundCheck(
        ExternalToolsOptions options,
        ILogger logger,
        CancellationToken stoppingToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _ = Task.Run(async () =>
        {
            try
            {
                await LogMissingToolsAsync(options, logger, DefaultProbeTimeout, ProbeExecutableAsync, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "External tools startup probe failed unexpectedly.");
            }
        }, CancellationToken.None);
    }

    public static Task<IReadOnlyList<string>> FindMissingToolsAsync(
        ExternalToolsOptions options,
        TimeSpan? probeTimeout = null,
        CancellationToken cancellationToken = default) =>
        FindMissingToolsAsync(options, probeTimeout ?? DefaultProbeTimeout, ProbeExecutableAsync, cancellationToken);

    internal static async Task LogMissingToolsAsync(
        ExternalToolsOptions options,
        ILogger logger,
        TimeSpan probeTimeout,
        AsyncToolProbe probe,
        CancellationToken cancellationToken = default)
    {
        var missing = await FindMissingToolsAsync(options, probeTimeout, probe, cancellationToken)
            .ConfigureAwait(false);
        if (missing.Count == 0)
        {
            return;
        }

        logger.LogWarning(
            "External audio tools unavailable: {MissingTools}. Audio conversion/MP3 decoding or YouTube downloads may fail until they are installed on PATH or configured under ExternalTools:BinaryFolder.",
            string.Join(", ", missing));
    }

    internal static async Task<IReadOnlyList<string>> FindMissingToolsAsync(
        ExternalToolsOptions options,
        TimeSpan probeTimeout,
        AsyncToolProbe probe,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(probeTimeout, TimeSpan.Zero);

        var targets = new (string Name, string Executable, string VersionArgument)[]
        {
            ("ffmpeg", options.ResolveFFmpegPath("ffmpeg"), "-version"),
            ("ffprobe", options.ResolveFFprobePath("ffprobe"), "-version"),
            ("yt-dlp", options.ResolveYtDlpPath("yt-dlp"), "--version")
        };

        var results = await Task.WhenAll(
            targets.Select(t => probe(t.Executable, t.VersionArgument, probeTimeout, cancellationToken)))
            .ConfigureAwait(false);

        var missing = new List<string>(targets.Length);
        for (var i = 0; i < targets.Length; i++)
        {
            if (!results[i])
            {
                missing.Add(targets[i].Name);
            }
        }

        return missing;
    }

    internal static async Task<bool> ProbeExecutableAsync(
        string executable,
        string versionArgument,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return false;
        }

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            process.StartInfo.ArgumentList.Add(versionArgument);
            process.OutputDataReceived += static (_, _) => { };
            process.ErrorDataReceived += static (_, _) => { };

            if (!process.Start())
            {
                return false;
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }
    }
}

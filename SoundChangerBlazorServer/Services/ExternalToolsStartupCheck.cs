using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Options;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Non-blocking startup probe that verifies ffmpeg, ffprobe, and yt-dlp can be launched
/// via the configured <see cref="ExternalToolsOptions"/> or the system PATH.
/// </summary>
public static class ExternalToolsStartupCheck
{
    internal delegate bool ToolProbe(string executable, string versionArgument, TimeSpan timeout);

    internal static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(5);

    public static void LogMissingTools(ExternalToolsOptions options, ILogger logger) =>
        LogMissingTools(options, logger, ProbeExecutable);

    internal static void LogMissingTools(
        ExternalToolsOptions options,
        ILogger logger,
        ToolProbe probe)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        var missing = FindMissingTools(options, DefaultProbeTimeout, probe);
        if (missing.Count == 0)
        {
            return;
        }

        logger.LogWarning(
            "External audio tools unavailable: {MissingTools}. Audio conversion/MP3 decoding or YouTube downloads may fail until they are installed on PATH or configured under ExternalTools:BinaryFolder.",
            string.Join(", ", missing));
    }

    public static IReadOnlyList<string> FindMissingTools(
        ExternalToolsOptions options,
        TimeSpan? probeTimeout = null) =>
        FindMissingTools(options, probeTimeout ?? DefaultProbeTimeout, ProbeExecutable);

    internal static IReadOnlyList<string> FindMissingTools(
        ExternalToolsOptions options,
        TimeSpan probeTimeout,
        ToolProbe probe)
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

        var available = new bool[targets.Length];
        Parallel.For(0, targets.Length, i =>
        {
            var target = targets[i];
            available[i] = probe(target.Executable, target.VersionArgument, probeTimeout);
        });

        var missing = new List<string>(targets.Length);
        for (var i = 0; i < targets.Length; i++)
        {
            if (!available[i])
            {
                missing.Add(targets[i].Name);
            }
        }

        return missing;
    }

    internal static bool ProbeExecutable(string executable, string versionArgument, TimeSpan timeout)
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

            var timeoutMs = (int)Math.Clamp(timeout.TotalMilliseconds, 1, int.MaxValue);
            if (!process.WaitForExit(timeoutMs))
            {
                TryKill(process);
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
            // Best-effort cleanup if the process already exited or cannot be terminated.
        }
    }
}

using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Audio;

public static class CoverArtExtractor
{
    internal const int MaxJpegBytes = 64 * 1024;
    private static readonly TimeSpan QueueTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(2);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<CoverArt?> TryExtractAsync(
        string path,
        int streamIndex,
        CancellationToken ct,
        ILogger? logger = null)
    {
        try
        {
            return await MediaProbe.RunGatedAsync(Gate, QueueTimeout,
                token => RunAsync(path, streamIndex, logger, token), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            logger?.LogWarning(
                "Skipped cover ({File}, {ExceptionType}).",
                LogRedaction.Summarize(Path.GetFileName(path)),
                ex.GetType().Name);
            return null;
        }
    }

    internal static ProcessStartInfo BuildStartInfo(string path, int index)
    {
        var info = FfmpegProcessHelper.CreateInputStartInfo(path,
        [
            "-max_alloc", "67108864",
            "-protocol_whitelist", "file", "-format_whitelist", MediaProbe.AllowedFormatWhitelist,
            "-codec_whitelist", $"{MediaProbe.AllowedCodecWhitelist},{MediaProbe.CoverArtCodecs}",
            "-max_pixels", MediaProbe.MaxCoverArtPixels, "-threads", "1"
        ]);
        string[] output =
        [
            "-map", "0:" + index.ToString(CultureInfo.InvariantCulture), "-an", "-sn", "-dn", "-frames:v", "1",
            "-vf", "scale=320:320:force_original_aspect_ratio=decrease,format=yuvj420p",
            "-map_metadata", "-1", "-c:v", "mjpeg", "-q:v", "4", "-threads", "1", "-f", "mjpeg", "pipe:1"
        ];
        foreach (var arg in output)
        {
            info.ArgumentList.Add(arg);
        }
        return info;
    }

    private static async Task<CoverArt?> RunAsync(string path, int index, ILogger? logger, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RunTimeout);
        using var process = Process.Start(BuildStartInfo(path, index))
            ?? throw new InvalidOperationException("Could not start FFmpeg.");
        using var registration = timeout.Token.Register(() => ProcessTree.TryKill(process));
        using var stderrReader = process.StandardError;
        var stderr = ProcessTree.DrainBoundedAsync(stderrReader);
        try
        {
            var bytes = new byte[MaxJpegBytes + 1];
            var count = await process.StandardOutput.BaseStream.ReadAtLeastAsync(
                bytes, bytes.Length, throwOnEndOfStream: false, timeout.Token).ConfigureAwait(false);
            if (count > MaxJpegBytes)
            {
                return null;
            }

            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return process.ExitCode == 0 && count >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff
                ? new CoverArt(bytes.AsSpan(0, count))
                : null;
        }
        finally
        {
            ProcessTree.TryKill(process);
            await WaitForCleanupAsync(process, stderr, CleanupTimeout, logger).ConfigureAwait(false);
        }
    }

    internal static async Task WaitForCleanupAsync(
        Process process,
        Task stderr,
        TimeSpan timeout,
        ILogger? logger = null)
    {
        // A descendant can keep the stderr pipe open even after FFmpeg exits.
        // Share one deadline across both waits, independent of caller cancellation.
        using var cleanup = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
            await stderr.WaitAsync(cleanup.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
        {
            logger?.LogWarning("FFmpeg cover cleanup timed out (pid {Pid}).", process.Id);
        }
    }
}

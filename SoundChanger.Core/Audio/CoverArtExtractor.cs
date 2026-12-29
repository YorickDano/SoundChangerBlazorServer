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

    public static Task<CoverArt?> TryExtractAsync(
        string path,
        int streamIndex,
        CancellationToken ct,
        ILogger? logger = null) =>
        TryExtractCoreAsync(path, () => BuildStartInfo(path, streamIndex), ct, logger);

    /// <summary>
    /// Re-encodes a local standalone image file (JPEG/PNG/WebP/BMP/GIF) into a sanitized
    /// 320×320 JPEG <see cref="CoverArt"/> using hardened FFmpeg demuxer/codec/pixel limits.
    /// Forces the single-image pipe demuxer from magic bytes so JFIF JPEGs never trigger
    /// FFmpeg's <c>image2</c> sequence demuxer.
    /// </summary>
    public static Task<CoverArt?> TryExtractFromImageAsync(
        string path,
        CancellationToken ct,
        ILogger? logger = null) =>
        TryExtractCoreAsync(path, () =>
        {
            var format = TryDetectStandaloneImageFormatFromFile(path);
            return format is null ? null : BuildImageStartInfo(path, format);
        }, ct, logger);

    private static async Task<CoverArt?> TryExtractCoreAsync(
        string path,
        Func<ProcessStartInfo?> buildStartInfo,
        CancellationToken ct,
        ILogger? logger)
    {
        try
        {
            var startInfo = buildStartInfo();
            if (startInfo is null)
            {
                return null;
            }

            return await MediaProbe.RunGatedAsync(Gate, QueueTimeout,
                token => RunAsync(startInfo, logger, token), ct).ConfigureAwait(false);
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

    internal static string? DetectStandaloneImageFormat(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
        {
            return "jpeg_pipe";
        }

        if (header.Length >= 8
            && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
            && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
        {
            return "png_pipe";
        }

        if (header.Length >= 12
            && header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
            && header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
        {
            return "webp_pipe";
        }

        if (header.Length >= 2 && header[0] == (byte)'B' && header[1] == (byte)'M')
        {
            return "bmp_pipe";
        }

        if (header.Length >= 6
            && header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'8'
            && (header[4] == (byte)'7' || header[4] == (byte)'9') && header[5] == (byte)'a')
        {
            return "gif";
        }

        return null;
    }

    private static string? TryDetectStandaloneImageFormatFromFile(string path)
    {
        Span<byte> header = stackalloc byte[12];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var read = stream.Read(header);
        return DetectStandaloneImageFormat(header[..read]);
    }

    internal static ProcessStartInfo BuildStartInfo(string path, int index) =>
        BuildCoreStartInfo(
            path,
            MediaProbe.AllowedFormatWhitelist,
            $"{MediaProbe.AllowedCodecWhitelist},{MediaProbe.CoverArtCodecs}",
            "0:" + index.ToString(CultureInfo.InvariantCulture));

    internal static ProcessStartInfo BuildImageStartInfo(string path, string inputFormat) =>
        BuildCoreStartInfo(
            path,
            inputFormat,
            MediaProbe.CoverArtCodecs,
            "0:v:0",
            forcedInputFormat: inputFormat);

    private static ProcessStartInfo BuildCoreStartInfo(
        string path,
        string formatWhitelist,
        string codecWhitelist,
        string streamMap,
        string? forcedInputFormat = null)
    {
        List<string> inputArgs =
        [
            "-max_alloc", "67108864",
            "-protocol_whitelist", "file", "-format_whitelist", formatWhitelist,
            "-codec_whitelist", codecWhitelist,
            "-max_pixels", MediaProbe.MaxCoverArtPixels, "-threads", "1"
        ];
        if (forcedInputFormat is not null)
        {
            inputArgs.Add("-f");
            inputArgs.Add(forcedInputFormat);
        }

        var info = FfmpegProcessHelper.CreateInputStartInfo(path, inputArgs);
        string[] output =
        [
            "-map", streamMap, "-an", "-sn", "-dn", "-frames:v", "1",
            "-vf", "scale=320:320:force_original_aspect_ratio=decrease,format=yuvj420p",
            "-map_metadata", "-1", "-c:v", "mjpeg", "-q:v", "4", "-threads", "1", "-f", "mjpeg", "pipe:1"
        ];
        foreach (var arg in output)
        {
            info.ArgumentList.Add(arg);
        }
        return info;
    }

    private static async Task<CoverArt?> RunAsync(ProcessStartInfo startInfo, ILogger? logger, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RunTimeout);
        using var process = Process.Start(startInfo)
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

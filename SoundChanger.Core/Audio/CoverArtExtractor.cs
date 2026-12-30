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

    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    internal static string? DetectStandaloneImageFormat(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(JpegSignature))
        {
            return "jpeg_pipe";
        }

        if (header.StartsWith(PngSignature))
        {
            return "png_pipe";
        }

        if (header.Length >= 12 && header.StartsWith("RIFF"u8) && header.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return "webp_pipe";
        }

        if (header.StartsWith("BM"u8))
        {
            return "bmp_pipe";
        }

        if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8))
        {
            return "gif";
        }

        return null;
    }

    private static string? TryDetectStandaloneImageFormatFromFile(string path)
    {
        Span<byte> header = stackalloc byte[12];
        using var stream = File.OpenRead(path);
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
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
            "-max_alloc", MediaProbe.MaxProbeAllocBytes,
            "-max_streams", MediaProbe.MaxInputStreams,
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

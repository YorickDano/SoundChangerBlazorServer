using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FFMpegCore;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Audio;

public enum MediaUploadDisposition
{
    KeepAsMp3,
    KeepAsWav,
    KeepAsFlac,
    KeepAsM4a,
    KeepAsOgg,
    KeepAsWebm,
    TranscodeToMp3
}

public readonly record struct MediaInspectionResult(
    AudioMediaInfo MediaInfo,
    MediaUploadDisposition Disposition,
    int? CoverStreamIndex = null);

internal sealed record ProbeResult(
    string FormatName,
    string AudioCodecName,
    AudioMediaInfo Info,
    int? CoverStreamIndex = null);

/// <summary>
/// Async-only media metadata probing, upload inspection, and FFmpeg/FFProbe input hardening.
/// Centralizes protocol, demuxer, and decoder whitelists, enforces bounded duration
/// verification against forged container headers, and fails closed without full-file decoding.
/// </summary>
public static class MediaProbe
{
    /// <summary>
    /// Allowed FFmpeg input container/demuxer formats (excludes obscure/high-risk demuxers
    /// such as asf, wv, ape, amr, hls, and concat).
    /// </summary>
    public const string AllowedFormatWhitelist =
        "mp3,wav,flac,ogg,mov,mp4,m4a,matroska,webm,aac,aiff";

    /// <summary>
    /// Allowed FFmpeg audio decoder names. FFmpeg matches exact decoder names (wildcards are
    /// not expanded), so explicit PCM variants and both <c>mp3</c>/<c>mp3float</c> are listed
    /// while video, image, and subtitle decoders (h264, hevc, png, mjpeg, etc.) are blocked
    /// for decoding; cover-art image decoders are allowed for ffprobe and thumbnail extraction only (see <see cref="ProbeArguments"/>).
    /// </summary>
    public const string AllowedCodecWhitelist =
        "mp3,mp3float,aac,aac_fixed,flac,vorbis,opus,libopus,alac," +
        "pcm_u8,pcm_s8,pcm_s16le,pcm_s16be,pcm_s24le,pcm_s24be," +
        "pcm_s32le,pcm_s32be,pcm_f32le,pcm_f32be,pcm_f64le,pcm_f64be," +
        "pcm_s64le,pcm_s64be,pcm_alaw,pcm_mulaw";

    public const string SafeInputArgs =
        $"-protocol_whitelist file -format_whitelist {AllowedFormatWhitelist} -codec_whitelist {AllowedCodecWhitelist}";

    /// <summary>
    /// Image decoders for embedded cover art (ID3v2 APIC, MP4 <c>covr</c>, FLAC PICTURE). ffprobe opens a decoder
    /// for every stream. Only ffprobe and CoverArtExtractor allow these codecs. Audio decode uses <c>-vn -map 0:a:0</c> and never opens them.
    /// </summary>
    internal const string CoverArtCodecs = "mjpeg,png,bmp,gif,webp";

    /// <summary>
    /// Largest cover ffprobe may decode (4096×4096). A larger cover is skipped with a decoder error;
    /// audio metadata is still read, so the upload is not rejected.
    /// </summary>
    internal const string MaxCoverArtPixels = "16777216";

    /// <summary>
    /// Maximum input streams (audio plus embedded cover art) allowed by ffprobe and cover extraction
    /// (1 audio stream plus up to 7 attached pictures). Prevents multi-cover OOM from crafted files
    /// containing dozens of embedded image streams.
    /// </summary>
    internal const string MaxInputStreams = "8";

    /// <summary>
    /// Maximum single memory allocation (64 MiB) allowed inside ffprobe and cover extraction.
    /// Blocks oversized per-frame buffers (such as 4096×4096 rgba64 PNGs) while keeping ample
    /// headroom for audio container tables.
    /// </summary>
    internal const string MaxProbeAllocBytes = "67108864";

    internal const int MaxProbeOutputChars = 64 * 1024;
    private static readonly TimeSpan ExitWaitAfterKill = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions ProbeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public const int MaxInternalChannels = 2;
    public const int MaxInternalSampleRateHz = 48_000;
    public const int MinInternalSampleRateHz = 8_000;

    /// <summary>Maximum allowed relative deviation between probed header duration and actual stream duration.</summary>
    public const double MaxDurationDeviationRatio = 0.05;

    /// <summary>
    /// Minimum absolute duration tolerance (150 ms) so short clips with standard MP3 frame
    /// padding (~26–52 ms) are not falsely rejected while forged headers are still caught.
    /// </summary>
    public const double MinDurationToleranceSeconds = 0.15;

    /// <summary>
    /// Headroom added above managed duration limits for FFmpeg <c>-t</c> caps and output guards
    /// so forged/oversized streams emit enough frames to trip explicit rejection rather than
    /// truncating silently, while still bounding runaway decodes and encodes.
    /// </summary>
    internal const double FfmpegCapMarginSeconds = 0.5;

    /// <summary>Upper bound for one ffprobe run; header-only probing of a valid file takes well under a second.</summary>
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    internal static readonly int MaxConcurrentUploadProbes = Math.Max(2, Environment.ProcessorCount);
    internal static readonly TimeSpan UploadProbeQueueTimeout = TimeSpan.FromSeconds(15);

    private static readonly SemaphoreSlim UploadProbeGate = new(MaxConcurrentUploadProbes, MaxConcurrentUploadProbes);

    private static readonly string[] SafeInputArgumentList = SafeInputArgs.Split(' ');

    /// <summary>
    /// Hardened ffprobe arguments: requests only needed format/stream entries (excluding tags),
    /// enforces protocol/format whitelists, and caps cover-art pixels (<see cref="MaxCoverArtPixels"/>),
    /// input streams (<see cref="MaxInputStreams"/>), and per-allocation memory (<see cref="MaxProbeAllocBytes"/>).
    /// </summary>
    private static readonly string[] ProbeArgumentList =
    [
        "-v", "error",
        "-of", "json",
        "-show_entries", "format=format_name,duration:stream=codec_type,codec_name,sample_rate,channels,duration,index,width,height:stream_disposition=attached_pic",
        "-protocol_whitelist", "file",
        "-format_whitelist", AllowedFormatWhitelist,
        "-codec_whitelist", $"{AllowedCodecWhitelist},{CoverArtCodecs}",
        "-max_pixels", MaxCoverArtPixels,
        "-max_streams", MaxInputStreams,
        "-max_alloc", MaxProbeAllocBytes
    ];

    private static readonly HashSet<string> DirectWavCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "pcm_u8",
        "pcm_s16le",
        "pcm_s24le",
        "pcm_s32le",
        "pcm_f32le"
    };

    public static IReadOnlyList<string> SafeInputArguments => SafeInputArgumentList;

    internal static IReadOnlyList<string> ProbeArguments => ProbeArgumentList;

    /// <summary>
    /// Computes the upper bound in seconds for an audio stream whose probed duration is
    /// <paramref name="expected"/>, allowing <see cref="MaxDurationDeviationRatio"/> plus
    /// <see cref="MinDurationToleranceSeconds"/>.
    /// </summary>
    public static double MaxAllowedDurationSeconds(TimeSpan expected) =>
        expected.TotalSeconds * (1.0 + MaxDurationDeviationRatio) + MinDurationToleranceSeconds;

    public static bool IsDurationDeviationExceeded(TimeSpan actualDuration, TimeSpan expectedDuration)
    {
        if (expectedDuration <= TimeSpan.Zero)
        {
            return actualDuration <= TimeSpan.Zero;
        }

        var toleranceSeconds = Math.Max(
            expectedDuration.TotalSeconds * MaxDurationDeviationRatio,
            MinDurationToleranceSeconds);

        return Math.Abs(actualDuration.TotalSeconds - expectedDuration.TotalSeconds) > toleranceSeconds;
    }

    /// <summary>
    /// Probes audio metadata asynchronously. Standard uncompressed WAV/AIFF headers are read
    /// directly in-process without decoding; compressed formats are probed via ffprobe with
    /// <see cref="ProbeArguments"/>. Returns <see langword="null"/> if the file cannot be probed
    /// or reports a non-positive duration (fail-closed; no full-file decode fallback).
    /// </summary>
    public static async Task<AudioMediaInfo?> ProbeAsync(
        string path,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var (info, error) = await TryProbeCoreAsync(path, logger, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            logger.LogWarning(
                "MediaProbe could not read audio metadata ({File}): {Reason}",
                LogRedaction.Summarize(Path.GetFileName(path)),
                DescribeProbeFailure(error));
        }

        return info;
    }

    /// <summary>
    /// Probes audio metadata asynchronously and throws
    /// <see cref="UserFacingException.UnreadableAudio"/> when the file cannot be probed
    /// or has a non-positive duration (fail-closed).
    /// </summary>
    public static async Task<AudioMediaInfo> ProbeOrThrowAsync(
        string path,
        CancellationToken cancellationToken = default,
        ILogger? logger = null)
    {
        var (info, error) = await TryProbeCoreAsync(path, logger, cancellationToken).ConfigureAwait(false);
        if (info is null || info.Value.Duration <= TimeSpan.Zero)
        {
            throw UserFacingException.UnreadableAudio(error);
        }

        return info.Value;
    }

    private static async Task<(AudioMediaInfo? Info, Exception? Error)> TryProbeCoreAsync(
        string path,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        ValidateExistingFile(path);
        cancellationToken.ThrowIfCancellationRequested();

        if (AudioInput.IsDirectFormat(path) && AudioInput.TryProbeDirect(path, out var directInfo))
        {
            return (directInfo.Duration > TimeSpan.Zero ? directInfo : null, null);
        }

        try
        {
            var probe = await AnalyseAsync(path, ProbeTimeout, logger, cancellationToken).ConfigureAwait(false);
            return (TryExtractMediaInfo(probe, out var probed) ? probed : null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    /// <summary>
    /// Returns cached metadata when sufficient for size/duration/bitrate checks, or probes the file via
    /// <see cref="ProbeOrThrowAsync"/> when duration, sample rate, or channel details (for lossless/Opus formats) are missing.
    /// </summary>
    public static Task<AudioMediaInfo> GetOrProbeAsync(
        string path,
        AudioMediaInfo cached,
        AudioOutputFormat outputFormat,
        CancellationToken cancellationToken = default,
        ILogger? logger = null)
    {
        var needsProbe = cached.Duration <= TimeSpan.Zero
            || cached.SampleRateHz <= 0
            || (AudioRanges.RequiresChannelCount(outputFormat) && cached.Channels <= 0);

        return needsProbe
            ? ProbeOrThrowAsync(path, cancellationToken, logger)
            : Task.FromResult(cached);
    }

    /// <summary>
    /// Probes an untrusted upload with <see cref="ProbeArguments"/> (ignoring filename extension),
    /// requiring a valid duration and audio stream, and classifies whether the file can be kept
    /// directly for browser playback or needs a compatible playback copy.
    /// </summary>
    public static async Task<MediaInspectionResult> InspectUploadAsync(
        string path,
        CancellationToken cancellationToken = default,
        ILogger? logger = null)
    {
        ValidateExistingFile(path);
        cancellationToken.ThrowIfCancellationRequested();

        ProbeResult probe;
        try
        {
            probe = await RunGatedAsync(
                UploadProbeGate,
                UploadProbeQueueTimeout,
                ct => AnalyseAsync(path, ProbeTimeout, logger, ct),
                cancellationToken).ConfigureAwait(false);
        }
        catch (UserFacingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw UserFacingException.UnreadableAudio(ex);
        }

        if (!TryExtractMediaInfo(probe, out var audioInfo))
        {
            throw UserFacingException.UnreadableAudio();
        }

        var disposition = ResolveDisposition(probe.FormatName, probe.AudioCodecName);
        if (disposition is MediaUploadDisposition.KeepAsM4a or MediaUploadDisposition.KeepAsWebm
            && !AudioContainerHeader.Matches(path, disposition))
        {
            disposition = MediaUploadDisposition.TranscodeToMp3;
        }

        return new MediaInspectionResult(audioInfo, disposition, probe.CoverStreamIndex);
    }

    /// <summary>
    /// Verifies that an MP3 file's actual packet stream duration matches its probed header
    /// duration within tolerance and does not exceed <paramref name="maxDuration"/>, catching
    /// forged Xing/VBRI headers (duration/decompression bombs) without re-encoding the file.
    /// </summary>
    public static Task<TimeSpan> VerifyMp3DurationAsync(
        string path,
        TimeSpan expectedDuration,
        TimeSpan maxDuration,
        CancellationToken cancellationToken = default) =>
        VerifyAudioDurationAsync(path, expectedDuration, maxDuration, cancellationToken);

    /// <summary>Packet scans share the upload probe limit and retain the processing timeout.</summary>
    internal static Task<TimeSpan> VerifyUploadDurationAsync(
        string path,
        TimeSpan expectedDuration,
        AudioLimitsOptions limits,
        TimeProvider clock,
        CancellationToken cancellationToken) =>
        RunGatedAsync(
            UploadProbeGate,
            UploadProbeQueueTimeout,
            ct => AsyncTimeout.RunJobAsync(
                AudioJobKind.Processing,
                limits,
                token => VerifyAudioDurationAsync(path, expectedDuration, limits.MaxTrackDuration, token),
                ct,
                clock),
            cancellationToken);

    /// <summary>Verify a compressed audio stream before retaining its native container.</summary>
    public static async Task<TimeSpan> VerifyAudioDurationAsync(
        string path,
        TimeSpan expectedDuration,
        TimeSpan maxDuration,
        CancellationToken cancellationToken = default)
    {
        ValidateExistingFile(path);
        cancellationToken.ThrowIfCancellationRequested();

        // Cap scanning just beyond the allowed deviation / maxDuration so a forged 18-hour file
        // is detected and stopped quickly instead of scanning to EOF.
        var scanCapSeconds = FfmpegProcessHelper.ComputeBoundedDurationCapSeconds(
            expectedDuration,
            maxDuration,
            AudioProcessor.DefaultMaxOutputDuration);

        var startInfo = FfmpegProcessHelper.CreateHardenedInputStartInfo(path);
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(scanCapSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-c:a");
        startInfo.ArgumentList.Add("copy");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("null");
        startInfo.ArgumentList.Add("-");
        startInfo.ArgumentList.Add("-progress");
        startInfo.ArgumentList.Add("pipe:1");

        var (lastOutTimeUs, exitCode, stderr) = await FfmpegProcessHelper.RunToCompletionAsync(
            startInfo,
            static async (stdout, ct) =>
            {
                long? last = null;
                while (await stdout.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                        && long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us)
                        && us >= 0)
                    {
                        last = us;
                    }
                }

                return last;
            },
            cancellationToken).ConfigureAwait(false);

        if (exitCode != 0)
        {
            throw UserFacingException.UnreadableAudio(
                new InvalidDataException($"ffmpeg exit {exitCode} (stderr: {LogRedaction.Summarize(stderr)})"));
        }

        if (lastOutTimeUs is null || lastOutTimeUs.Value <= 0)
        {
            throw UserFacingException.UnreadableAudio();
        }

        var actualDuration = TimeSpan.FromTicks(lastOutTimeUs.Value * 10);

        if (actualDuration > maxDuration)
        {
            throw UserFacingException.TrackTooLong(actualDuration, maxDuration);
        }

        if (IsDurationDeviationExceeded(actualDuration, expectedDuration))
        {
            throw UserFacingException.UnreadableAudio();
        }

        return actualDuration;
    }

    internal static void ValidateExistingFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Audio file was not found.");
        }
    }

    internal static async Task<T> RunGatedAsync<T>(
        SemaphoreSlim gate,
        TimeSpan queueTimeout,
        Func<CancellationToken, Task<T>> body,
        CancellationToken cancellationToken)
    {
        if (!await gate.WaitAsync(queueTimeout, cancellationToken).ConfigureAwait(false))
        {
            // Retrying the whole job here could repeat a completed download.
            throw UserFacingException.ServerBusy(retryableCapacity: false);
        }

        try
        {
            return await body(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal static Task<ProbeResult> AnalyseAsync(
        string path,
        CancellationToken cancellationToken = default) =>
        AnalyseAsync(path, ProbeTimeout, logger: null, cancellationToken);

    internal static Task<ProbeResult> AnalyseAsync(
        string path,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        AnalyseAsync(path, timeout, logger: null, cancellationToken);

    private static async Task<ProbeResult> AnalyseAsync(
        string path,
        TimeSpan timeout,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo(GlobalFFOptions.GetFFProbeBinaryPath(GlobalFFOptions.Current))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in ProbeArgumentList)
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(path);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start ffprobe.");

        var stdoutTask = ProcessTree.DrainBoundedAsync(process.StandardOutput, MaxProbeOutputChars);
        var stderrTask = ProcessTree.DrainBoundedAsync(process.StandardError);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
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
                logger?.LogWarning(
                    "ffprobe (pid {Pid}) did not exit within {TimeoutSeconds:0} s after kill.",
                    process.Id,
                    ExitWaitAfterKill.TotalSeconds);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw new TimeoutException($"ffprobe did not finish within {timeout.TotalSeconds:0} s.", ex);
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new ProbeExitException(process.ExitCode, stderr);
        }

        return ParseProbeOutput(stdout);
    }

    private sealed class ProbeExitException(int exitCode, string stderr)
        : InvalidOperationException($"ffprobe exited with code {exitCode} (stderr: {LogRedaction.Summarize(stderr)})");

    // Launch and parsing exceptions can include executable paths or untrusted metadata.
    private static string DescribeProbeFailure(Exception error) =>
        error is ProbeExitException ? error.Message : error.GetType().Name;

    internal static ProbeResult ParseProbeOutput(string json)
    {
        var parsed = JsonSerializer.Deserialize<FfprobeOutput>(json, ProbeJsonOptions)
            ?? throw new InvalidDataException("ffprobe returned empty JSON output.");

        var formatName = parsed.Format?.FormatName ?? string.Empty;
        var audioStream = parsed.Streams?.FirstOrDefault(
            static s => string.Equals(s.CodecType, "audio", StringComparison.OrdinalIgnoreCase));

        // Native containers are served unchanged. Only embedded artwork may accompany
        // the audio as a video stream.
        if (audioStream is null || parsed.Streams!.Any(static s =>
                s.CodecType == "subtitle" || (s.CodecType == "video" && s.Disposition?.AttachedPic != 1)))
        {
            return new ProbeResult(formatName, string.Empty, default);
        }

        var formatDuration = ParseDuration(parsed.Format?.Duration);
        var streamDuration = ParseDuration(audioStream.Duration);
        var duration = formatDuration >= streamDuration ? formatDuration : streamDuration;
        var sampleRateHz = ParseSampleRate(audioStream.SampleRate);
        var channels = audioStream.Channels is > 0 ? audioStream.Channels.Value : 0;

        return new ProbeResult(
            formatName,
            audioStream.CodecName ?? string.Empty,
            new AudioMediaInfo(duration, sampleRateHz, channels),
            SelectCoverStream(parsed.Streams!));
    }

    private static int? SelectCoverStream(IEnumerable<FfprobeStream> streams) =>
        streams.FirstOrDefault(s => s is { Index: >= 0, Width: > 0, Height: > 0, Disposition.AttachedPic: 1 })?.Index;

    internal static bool TryExtractMediaInfo(ProbeResult? probe, out AudioMediaInfo result)
    {
        if (probe is not null
            && !string.IsNullOrWhiteSpace(probe.AudioCodecName)
            && probe.Info.Duration > TimeSpan.Zero)
        {
            result = probe.Info;
            return true;
        }

        result = default;
        return false;
    }

    private static TimeSpan ParseDuration(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds)
            || seconds <= 0
            || seconds >= TimeSpan.MaxValue.TotalSeconds)
        {
            return TimeSpan.Zero;
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static int ParseSampleRate(string? raw) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rate) && rate > 0
            ? rate
            : 0;

    private sealed class FfprobeOutput
    {
        public FfprobeFormat? Format { get; init; }
        public List<FfprobeStream>? Streams { get; init; }
    }

    private sealed class FfprobeFormat
    {
        public string? FormatName { get; init; }
        public string? Duration { get; init; }
    }

    private sealed class FfprobeDisposition
    {
        public int AttachedPic { get; init; }
    }

    private sealed class FfprobeStream
    {
        public int? Index { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public FfprobeDisposition? Disposition { get; init; }
        public string? CodecType { get; init; }
        public string? CodecName { get; init; }
        public string? SampleRate { get; init; }
        public int? Channels { get; init; }
        public string? Duration { get; init; }
    }

    internal static MediaUploadDisposition ResolveDisposition(string formatName, string audioCodecName)
    {
        var formats = formatName.Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (formats.Any(f => f.Equals("mp3", StringComparison.OrdinalIgnoreCase))
            && audioCodecName.Equals("mp3", StringComparison.OrdinalIgnoreCase))
        {
            return MediaUploadDisposition.KeepAsMp3;
        }

        if (formats.Any(f => f.Equals("wav", StringComparison.OrdinalIgnoreCase))
            && DirectWavCodecs.Contains(audioCodecName))
        {
            return MediaUploadDisposition.KeepAsWav;
        }

        return audioCodecName switch
        {
            "flac" when formats.Contains("flac") => MediaUploadDisposition.KeepAsFlac,
            "aac" when formats.Contains("m4a") => MediaUploadDisposition.KeepAsM4a,
            "opus" or "vorbis" when formats.Contains("ogg") => MediaUploadDisposition.KeepAsOgg,
            "opus" or "vorbis" when formats.Contains("webm") => MediaUploadDisposition.KeepAsWebm,
            _ => MediaUploadDisposition.TranscodeToMp3
        };
    }
}

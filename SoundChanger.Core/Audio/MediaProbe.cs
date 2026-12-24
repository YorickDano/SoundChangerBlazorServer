using System.Diagnostics;
using System.Globalization;
using FFMpegCore;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Audio;

public enum MediaUploadDisposition
{
    KeepAsMp3,
    KeepAsWav,
    TranscodeToMp3
}

public readonly record struct MediaInspectionResult(
    AudioMediaInfo MediaInfo,
    MediaUploadDisposition Disposition);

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
    /// for decoding; cover-art image decoders are allowed for ffprobe only (see <see cref="ProbeArgs"/>).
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
    /// for every stream, so these are allowed for probing only; ffmpeg decode uses <c>-vn -map 0:a:0</c> and never opens them.
    /// </summary>
    private const string CoverArtCodecs = "mjpeg,png,bmp";

    /// <summary>
    /// Largest cover ffprobe may decode (4096×4096). A larger cover is skipped with a decoder error;
    /// audio metadata is still read, so the upload is not rejected.
    /// </summary>
    private const string MaxCoverArtPixels = "16777216";

    /// <summary><see cref="SafeInputArgs"/> for ffprobe: same protocol/format whitelists, audio plus cover-art decoders capped by <see cref="MaxCoverArtPixels"/>.</summary>
    internal const string ProbeArgs =
        $"-protocol_whitelist file -format_whitelist {AllowedFormatWhitelist} -codec_whitelist {AllowedCodecWhitelist},{CoverArtCodecs} -max_pixels {MaxCoverArtPixels}";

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

    /// <summary>Upper bound for one ffprobe run; header-only probing of a valid file takes well under a second.</summary>
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    internal static readonly int MaxConcurrentUploadProbes = Math.Max(2, Environment.ProcessorCount);
    internal static readonly TimeSpan UploadProbeQueueTimeout = TimeSpan.FromSeconds(15);

    private static readonly SemaphoreSlim UploadProbeGate = new(MaxConcurrentUploadProbes, MaxConcurrentUploadProbes);

    private static readonly string[] SafeInputArgumentList =
    [
        "-protocol_whitelist", "file",
        "-format_whitelist", AllowedFormatWhitelist,
        "-codec_whitelist", AllowedCodecWhitelist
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

    public static void ApplySafeInputArguments(FFMpegInputOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.WithCustomArgument(SafeInputArgs);
    }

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
    /// directly in-process without decoding; compressed formats are probed via FFProbe with
    /// <see cref="ProbeArgs"/>. Returns <see langword="null"/> if the file cannot be probed
    /// or reports a non-positive duration (fail-closed; no full-file decode fallback).
    /// </summary>
    public static async Task<AudioMediaInfo?> ProbeAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ValidateExistingFile(path);
        cancellationToken.ThrowIfCancellationRequested();

        if (AudioInput.IsDirectFormat(path) && AudioInput.TryProbeDirect(path, out var directInfo))
        {
            return directInfo.Duration > TimeSpan.Zero ? directInfo : null;
        }

        try
        {
            var mediaInfo = await AnalyseAsync(path, cancellationToken).ConfigureAwait(false);
            return TryExtractMediaInfo(mediaInfo, out var probed) ? probed : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            CoreDiagnostics.Warn($"MediaProbe could not read audio metadata ({LogRedaction.Summarize(Path.GetFileName(path))}): {ex.Message}", ex);
            return null;
        }
    }

    /// <summary>
    /// Probes audio metadata asynchronously and throws
    /// <see cref="UserFacingException.UnreadableAudio"/> when the file cannot be probed
    /// or has a non-positive duration (fail-closed).
    /// </summary>
    public static async Task<AudioMediaInfo> ProbeOrThrowAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var info = await ProbeAsync(path, cancellationToken).ConfigureAwait(false);
        if (info is null || info.Value.Duration <= TimeSpan.Zero)
        {
            throw UserFacingException.UnreadableAudio();
        }

        return info.Value;
    }

    /// <summary>
    /// Returns cached metadata when sufficient for size/duration checks, or probes the file via
    /// <see cref="ProbeOrThrowAsync"/> when duration or WAV format details are missing.
    /// </summary>
    public static Task<AudioMediaInfo> GetOrProbeAsync(
        string path,
        AudioMediaInfo cached,
        AudioOutputFormat outputFormat,
        CancellationToken cancellationToken = default)
    {
        var needsProbe = cached.Duration <= TimeSpan.Zero
            || (outputFormat == AudioOutputFormat.Wav && (cached.SampleRateHz <= 0 || cached.Channels <= 0));

        return needsProbe
            ? ProbeOrThrowAsync(path, cancellationToken)
            : Task.FromResult(cached);
    }

    /// <summary>
    /// Probes an untrusted upload with <see cref="ProbeArgs"/> (ignoring filename extension),
    /// requiring a valid duration and audio stream, and classifies whether the file can be kept
    /// directly as MP3/WAV or must be transcoded to MP3.
    /// </summary>
    public static async Task<MediaInspectionResult> InspectUploadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ValidateExistingFile(path);
        cancellationToken.ThrowIfCancellationRequested();

        IMediaAnalysis mediaInfo;
        try
        {
            mediaInfo = await RunGatedAsync(
                UploadProbeGate,
                UploadProbeQueueTimeout,
                ct => AnalyseAsync(path, ct),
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
            CoreDiagnostics.Warn($"MediaProbe rejected upload ({LogRedaction.Summarize(Path.GetFileName(path))}): {ex.Message}", ex);
            throw UserFacingException.UnreadableAudio();
        }

        if (!TryExtractMediaInfo(mediaInfo, out var audioInfo))
        {
            throw UserFacingException.UnreadableAudio();
        }

        var formatName = mediaInfo.Format.FormatName ?? string.Empty;
        var audioCodecName = mediaInfo.PrimaryAudioStream?.CodecName ?? string.Empty;
        var disposition = ResolveDisposition(formatName, audioCodecName);

        return new MediaInspectionResult(audioInfo, disposition);
    }

    /// <summary>
    /// Verifies that an MP3 file's actual packet stream duration matches its probed header
    /// duration within tolerance and does not exceed <paramref name="maxDuration"/>, catching
    /// forged Xing/VBRI headers (duration/decompression bombs) without re-encoding the file.
    /// </summary>
    public static async Task<TimeSpan> VerifyMp3DurationAsync(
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

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Could not start FFmpeg to validate MP3 duration.");
        }

        using var ctRegistration = cancellationToken.Register(static state =>
        {
            ProcessTree.TryKill((Process)state!);
        }, process);

        var stderrTask = ProcessTree.DrainBoundedAsync(process.StandardError);
        long? lastOutTimeUs = null;

        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us)
                    && us >= 0)
                {
                    lastOutTimeUs = us;
                }
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                CoreDiagnostics.Warn($"MediaProbe MP3 verification failed ({LogRedaction.Summarize(Path.GetFileName(path))}, exit {process.ExitCode}): {stderr}");
                throw UserFacingException.UnreadableAudio();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ProcessTree.TryKill(process);
            throw;
        }
        catch
        {
            ProcessTree.TryKill(process);
            throw;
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
            throw new FileNotFoundException($"Audio file '{path}' was not found.", path);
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
            throw UserFacingException.ServerBusy();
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

    internal static Task<IMediaAnalysis> AnalyseAsync(
        string path,
        CancellationToken cancellationToken = default) =>
        AnalyseAsync(path, ProbeTimeout, cancellationToken);

    internal static async Task<IMediaAnalysis> AnalyseAsync(
        string path,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            return await FFProbe.AnalyseAsync(path, customArguments: ProbeArgs, cancellationToken: timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken); // killed process surfaces as a non-zero exit code
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException($"ffprobe did not finish within {timeout.TotalSeconds:0} s.", ex);
        }
    }

    internal static bool TryExtractMediaInfo(IMediaAnalysis? mediaInfo, out AudioMediaInfo result)
    {
        var stream = mediaInfo?.PrimaryAudioStream;
        if (mediaInfo is not null && stream is not null && mediaInfo.Duration > TimeSpan.Zero)
        {
            result = new AudioMediaInfo(
                mediaInfo.Duration,
                stream.SampleRateHz ?? 0,
                stream.Channels ?? 0);
            return true;
        }

        result = default;
        return false;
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

        return MediaUploadDisposition.TranscodeToMp3;
    }
}

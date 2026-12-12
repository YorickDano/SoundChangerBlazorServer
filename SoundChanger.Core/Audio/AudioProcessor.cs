using System.Diagnostics;
using FFMpegCore;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Applies tempo/pitch/volume changes with SoundTouch and writes WAV or MP3 files.
/// Tempo and pitch are independent: changing one does not affect the other.
/// </summary>
public static class AudioProcessor
{
    public const double MinTempo = 0.1;
    public const double MaxTempo = 2.0;
    public const double MinPitch = 0.1;
    public const double MaxPitch = 2.0;
    public const double MinLivePreviewTempo = 0.25;
    public const double MinLivePreviewPitch = 0.25;
    public const double MinVolume = 0.0;
    public const double MaxVolume = 10.0;
    public const double MinBass = 0.0;
    public const double MaxBass = 2.0;
    public const double MinQuality = 0.25;
    public const double MaxQuality = 1.0;
    public const int MinMp3Bitrate = 64;
    public const int MaxMp3Bitrate = 320;
    public const int DefaultMp3Bitrate = 192;

    /// <summary>Valid MPEG-1 / MPEG-2 / MPEG-2.5 Layer III sample rates, descending.</summary>
    private static readonly int[] MpegSampleRates = [48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000];

    /// <summary>
    /// Snaps a scaled target sample rate to the nearest valid MPEG Layer III rate
    /// (at or below <paramref name="sourceSampleRate"/>) so LAME never inserts an
    /// uncontrolled second resample stage.
    /// </summary>
    public static int SnapToMpegSampleRate(int targetSampleRate, int sourceSampleRate)
    {
        var ceiling = Math.Max(8000, sourceSampleRate);
        var clamped = Math.Clamp(targetSampleRate, 8000, ceiling);

        var best = 8000;
        var bestDistance = int.MaxValue;

        foreach (var candidate in MpegSampleRates)
        {
            if (candidate > ceiling)
            {
                continue;
            }

            var distance = Math.Abs(candidate - clamped);
            if (distance == 0) return candidate; 

            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>
    /// Points FFMpegCore at an explicit directory containing ffmpeg/ffprobe binaries.
    /// When left unset, FFMpegCore resolves ffmpeg and ffprobe from the system PATH
    /// identically on Windows and Linux.
    /// </summary>
    public static void ConfigureFFmpeg(string? binaryFolder)
    {
        if (string.IsNullOrWhiteSpace(binaryFolder))
        {
            return;
        }

        GlobalFFOptions.Configure(new FFOptions
        {
            BinaryFolder = binaryFolder
        });
    }

    public static async Task ProcessAsync(
        string inputPath,
        string outputPath,
        AudioFileChangeSettings settings,
        int? mp3Bitrate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(settings);

        var outputExtension = Path.GetExtension(outputPath).ToLowerInvariant();

        if (outputExtension is not ".wav" and not ".mp3")
        {
            throw new NotSupportedException($"Unsupported output format '{outputExtension}'.");
        }

        var writeMp3 = outputExtension == ".mp3";
        var wavPath = writeMp3
            ? Path.Combine(Path.GetTempPath(), $"soundchanger-{Guid.NewGuid():N}.wav")
            : outputPath;

        try
        {
            using var reader = await AudioInput.OpenAsync(inputPath, cancellationToken).ConfigureAwait(false);
            var channels = reader.WaveFormat.Channels;

            await Task.Run(() => WriteEffectsWav(reader, wavPath, settings, cancellationToken), cancellationToken)
                      .ConfigureAwait(false);

            if (writeMp3)
            {
                await ConvertToMp3Async(
                    wavPath,
                    outputPath,
                    mp3Bitrate ?? settings.Mp3Bitrate,
                    channels,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            TryDelete(outputPath);
            throw;
        }
        finally
        {
            if (writeMp3)
            {
                TryDelete(wavPath);
            }
        }
    }

    public static Task ConvertToMp3Async(
        string inputPath,
        string outputPath,
        int bitrate = DefaultMp3Bitrate,
        CancellationToken cancellationToken = default) =>
        ConvertToMp3Async(inputPath, outputPath, bitrate, channels: null, cancellationToken);

    public static async Task ConvertToMp3Async(
        string inputPath,
        string outputPath,
        int bitrate,
        int? channels,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException($"Audio file '{inputPath}' was not found.", inputPath);
        }

        var normalizedBitrate = Math.Clamp(bitrate, MinMp3Bitrate, MaxMp3Bitrate);
        var normalizedChannels = channels is > 0 ? Math.Clamp(channels.Value, 1, 2) : 2;

        try
        {
            var converted = await FFMpegArguments
                .FromFileInput(inputPath)
                .OutputToFile(outputPath, overwrite: true, options => options
                    .WithAudioCodec("libmp3lame")
                    .WithCustomArgument($"-vn -ac {normalizedChannels} -b:a {normalizedBitrate}k"))
                .CancellableThrough(cancellationToken)
                .ProcessAsynchronously()
                .ConfigureAwait(false);

            if (!converted.Success)
            {
                throw new InvalidOperationException($"FFmpeg could not convert '{inputPath}' to MP3.");
            }
        }
        catch
        {
            TryDelete(outputPath);
            throw;
        }
    }

    public static Task CutAsync(
        string inputPath,
        string outputPath,
        double startSeconds,
        double endSeconds,
        int mp3Bitrate = DefaultMp3Bitrate,
        CancellationToken cancellationToken = default)
    {
        var outputExtension = string.IsNullOrWhiteSpace(outputPath)
            ? string.Empty
            : Path.GetExtension(outputPath).ToLowerInvariant();

        var settings = new AudioCutSettings
        {
            StartSeconds = startSeconds,
            EndSeconds = endSeconds,
            Mode = AudioCutMode.KeepSelection,
            OutputFormat = outputExtension == ".wav" ? AudioOutputFormat.Wav : AudioOutputFormat.Mp3,
            Mp3Bitrate = mp3Bitrate
        };

        return CutAsync(inputPath, outputPath, settings, cancellationToken);
    }

    public static async Task CutAsync(
        string inputPath,
        string outputPath,
        AudioCutSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(settings);

        if (!double.IsFinite(settings.StartSeconds)
            || !double.IsFinite(settings.EndSeconds)
            || settings.StartSeconds < 0
            || settings.EndSeconds <= settings.StartSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "The cut range is invalid.");
        }

        var outputExtension = Path.GetExtension(outputPath).ToLowerInvariant();
        if (outputExtension is not ".mp3" and not ".wav")
        {
            throw new NotSupportedException($"Unsupported output format '{outputExtension}'.");
        }

        var writeMp3 = outputExtension == ".mp3";
        var wavPath = writeMp3
            ? Path.Combine(Path.GetTempPath(), $"soundchanger-cut-{Guid.NewGuid():N}.wav")
            : outputPath;

        try
        {
            using var reader = await AudioInput.OpenAsync(inputPath, cancellationToken).ConfigureAwait(false);
            var channels = reader.WaveFormat.Channels;

            await Task.Run(() => WriteCutWav(reader, wavPath, settings, cancellationToken), cancellationToken)
                      .ConfigureAwait(false);

            if (writeMp3)
            {
                await ConvertToMp3Async(
                    wavPath,
                    outputPath,
                    settings.Mp3Bitrate,
                    channels,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            TryDelete(outputPath);
            throw;
        }
        finally
        {
            if (writeMp3)
            {
                TryDelete(wavPath);
            }
        }
    }

    public readonly record struct AudioMediaInfo(TimeSpan Duration, int SampleRate, int Channels);

    public static TimeSpan GetDuration(string path) => GetAudioInfo(path).Duration;

    public static AudioMediaInfo GetAudioInfo(string path)
    {
        ValidateExistingAudioFile(path);

        // Probe compressed formats with FFProbe when available (avoids decoding whole files
        // and supports formats like .ogg/.opus/.flac/.mp3 consistently across all platforms).
        if (!IsDirectWaveFormat(path))
        {
            try
            {
                if (TryExtractMediaInfo(FFProbe.Analyse(path), out var probed))
                {
                    return probed;
                }
            }
            catch
            {
                // Fall back to AudioInput when FFProbe is unavailable or cannot parse metadata.
            }
        }

        using var reader = AudioInput.Open(path);
        return new AudioMediaInfo(reader.TotalTime, reader.WaveFormat.SampleRate, reader.WaveFormat.Channels);
    }

    public static async Task<AudioMediaInfo> GetAudioInfoAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ValidateExistingAudioFile(path);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsDirectWaveFormat(path))
        {
            try
            {
                var mediaInfo = await FFProbe.AnalyseAsync(path, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (TryExtractMediaInfo(mediaInfo, out var probed))
                {
                    return probed;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to cancellable AudioInput.OpenAsync when FFProbe is unavailable or cannot parse metadata.
            }
        }

        using var reader = await AudioInput.OpenAsync(path, cancellationToken).ConfigureAwait(false);
        return new AudioMediaInfo(reader.TotalTime, reader.WaveFormat.SampleRate, reader.WaveFormat.Channels);
    }

    private static void ValidateExistingAudioFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Audio file '{path}' was not found.", path);
        }
    }

    private static bool IsDirectWaveFormat(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".wav" or ".aiff";

    private static bool TryExtractMediaInfo(IMediaAnalysis mediaInfo, out AudioMediaInfo result)
    {
        if (mediaInfo.Duration > TimeSpan.Zero)
        {
            var stream = mediaInfo.PrimaryAudioStream;
            result = new AudioMediaInfo(
                mediaInfo.Duration,
                stream?.SampleRateHz ?? 0,
                stream?.Channels ?? 0);
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>
    /// Probes audio metadata asynchronously and throws
    /// <see cref="AudioLimitExceededException.UnreadableAudio"/> when the file
    /// cannot be decoded or has zero duration (fail-closed).
    /// </summary>
    public static async Task<AudioMediaInfo> ProbeAudioInfoOrThrowAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        AudioMediaInfo info;
        try
        {
            info = await GetAudioInfoAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not read audio metadata for '{path}': {ex.Message}");
            info = default;
        }

        if (info.Duration <= TimeSpan.Zero)
        {
            throw AudioLimitExceededException.UnreadableAudio();
        }

        return info;
    }

    /// <summary>
    /// Returns cached metadata when sufficient for size/duration checks, or
    /// probes the file via <see cref="ProbeAudioInfoOrThrowAsync"/> when
    /// duration or WAV format details are missing.
    /// </summary>
    public static Task<AudioMediaInfo> EnsureAudioInfoAsync(
        string path,
        TimeSpan duration,
        int sampleRate,
        int channels,
        AudioOutputFormat outputFormat,
        CancellationToken cancellationToken = default)
    {
        var needsProbe = duration <= TimeSpan.Zero
            || (outputFormat == AudioOutputFormat.Wav && (sampleRate <= 0 || channels <= 0));

        return needsProbe
            ? ProbeAudioInfoOrThrowAsync(path, cancellationToken)
            : Task.FromResult(new AudioMediaInfo(duration, sampleRate, channels));
    }

    private static void WriteEffectsWav(
        AudioInput reader,
        string outputPath,
        AudioFileChangeSettings settings,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sourceFormat = reader.WaveFormat;

        // SoundTouch requires 32-bit IEEE float input. AudioInput always supplies it.
        ISampleProvider samples = new SoundTouchSampleProvider(reader)
        {
            Tempo = Math.Clamp(settings.Tempo, MinTempo, MaxTempo),
            Pitch = Math.Clamp(settings.Pitch, MinPitch, MaxPitch)
        };

        var bass = Math.Clamp(settings.Bass, MinBass, MaxBass);
        if (Math.Abs(bass - 1.0) > 0.001)
        {
            var gainDb = (float)((bass - 1.0) * 10.0);
            samples = new BassBoostSampleProvider(samples, gainDb);
        }

        var volume = Math.Clamp(settings.Volume, MinVolume, MaxVolume);
        if (Math.Abs(volume - 1.0) > 0.0001)
        {
            samples = new VolumeSampleProvider(samples) { Volume = (float)volume };
        }

        // Quality below 1.0 lowers the output sample rate, snapped to valid MPEG Layer III rates.
        var quality = Math.Clamp(settings.Quality, MinQuality, MaxQuality);
        if (quality < 0.999)
        {
            var rawTargetRate = (int)Math.Round(sourceFormat.SampleRate * quality);
            var targetSampleRate = SnapToMpegSampleRate(rawTargetRate, sourceFormat.SampleRate);
            if (targetSampleRate >= 8000 && targetSampleRate < sourceFormat.SampleRate)
            {
                samples = new WdlResamplingSampleProvider(samples, targetSampleRate);
            }
        }

        // Soft-knee limiter matches the live Web Audio DynamicsCompressor so high
        // volume/bass exports stay loud and clean instead of hard-clipping.
        samples = new LimiterSampleProvider(samples);

        // Final safety clamp before 16-bit PCM quantization.
        samples = new ClampingSampleProvider(samples);

        if (cancellationToken.CanBeCanceled)
        {
            samples = new CancellableSampleProvider(samples, cancellationToken);
        }

        WaveFileWriter.CreateWaveFile16(outputPath, samples);
    }

    private static void WriteCutWav(
        AudioInput reader,
        string outputPath,
        AudioCutSettings settings,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ISampleProvider samples = new AudioCutSampleProvider(reader, reader.TotalTime, settings);
        samples = new ClampingSampleProvider(samples);

        if (cancellationToken.CanBeCanceled)
        {
            samples = new CancellableSampleProvider(samples, cancellationToken);
        }

        WaveFileWriter.CreateWaveFile16(outputPath, samples);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A leftover temporary file is not worth masking the original error.
        }
    }

    private sealed class CancellableSampleProvider(
        ISampleProvider source,
        CancellationToken cancellationToken) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(Span<float> buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return source.Read(buffer);
        }
    }
}

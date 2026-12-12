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
    public const double MinVolume = 0.0;
    public const double MaxVolume = 10.0;
    public const double MinBass = 0.0;
    public const double MaxBass = 2.0;
    public const double MinQuality = 0.25;
    public const double MaxQuality = 1.0;
    public const int MinMp3Bitrate = 64;
    public const int MaxMp3Bitrate = 320;
    public const int DefaultMp3Bitrate = 192;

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
            await Task.Run(() => WriteEffectsWav(inputPath, wavPath, settings, cancellationToken), cancellationToken)
                      .ConfigureAwait(false);

            if (writeMp3)
            {
                await ConvertToMp3Async(wavPath, outputPath, mp3Bitrate ?? settings.Mp3Bitrate, cancellationToken)
                    .ConfigureAwait(false);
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

    public static async Task ConvertToMp3Async(
        string inputPath,
        string outputPath,
        int bitrate = DefaultMp3Bitrate,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException($"Audio file '{inputPath}' was not found.", inputPath);
        }

        var normalizedBitrate = Math.Clamp(bitrate, MinMp3Bitrate, MaxMp3Bitrate);

        try
        {
            var converted = await FFMpegArguments
                .FromFileInput(inputPath)
                .OutputToFile(outputPath, overwrite: true, options => options
                    .WithAudioCodec("libmp3lame")
                    .WithCustomArgument($"-vn -ac 2 -b:a {normalizedBitrate}k"))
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
            await Task.Run(() => WriteCutWav(inputPath, wavPath, settings, cancellationToken), cancellationToken)
                      .ConfigureAwait(false);

            if (writeMp3)
            {
                await ConvertToMp3Async(wavPath, outputPath, settings.Mp3Bitrate, cancellationToken)
                    .ConfigureAwait(false);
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
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Audio file '{path}' was not found.", path);
        }

        // Probe compressed formats with FFProbe when available (avoids decoding whole files
        // and supports formats like .ogg/.opus/.flac/.mp3 consistently across all platforms).
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not ".wav" and not ".aiff")
        {
            try
            {
                var mediaInfo = FFProbe.Analyse(path);
                if (mediaInfo.Duration > TimeSpan.Zero)
                {
                    var stream = mediaInfo.PrimaryAudioStream;
                    return new AudioMediaInfo(
                        mediaInfo.Duration,
                        stream?.SampleRateHz ?? 0,
                        stream?.Channels ?? 0);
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

    /// <summary>
    /// Probes audio metadata on a background thread and throws
    /// <see cref="AudioLimitExceededException.UnreadableAudio"/> when the file
    /// cannot be decoded or has zero duration (fail-closed).
    /// </summary>
    public static async Task<AudioMediaInfo> ProbeAudioInfoOrThrowAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var info = await Task.Run(() =>
        {
            try
            {
                return GetAudioInfo(path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"Could not read audio metadata for '{path}': {ex.Message}");
                return default;
            }
        }, cancellationToken).ConfigureAwait(false);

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
        string inputPath,
        string outputPath,
        AudioFileChangeSettings settings,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var reader = AudioInput.Open(inputPath, cancellationToken);

        var sourceFormat = reader.WaveFormat;

        // SoundTouch requires 32-bit IEEE float input. AudioInput always supplies it.
        ISampleProvider samples = new SoundTouchSampleProvider(reader)
        {
            Tempo = Math.Clamp(settings.Tempo, MinTempo, MaxTempo),
            Pitch = Math.Clamp(settings.Pitch, MinTempo, MaxTempo)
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

        // Quality below 1.0 lowers the output sample rate.
        var quality = Math.Clamp(settings.Quality, MinQuality, MaxQuality);
        if (quality < 0.999)
        {
            var targetSampleRate = (int)Math.Round(sourceFormat.SampleRate * quality);
            if (targetSampleRate >= 8000 && targetSampleRate < sourceFormat.SampleRate)
            {
                samples = new WdlResamplingSampleProvider(samples, targetSampleRate);
            }
        }

        // Prevent overflow when the volume is above 1.0 or SoundTouch overshoots.
        samples = new ClampingSampleProvider(samples);

        if (cancellationToken.CanBeCanceled)
        {
            samples = new CancellableSampleProvider(samples, cancellationToken);
        }

        WaveFileWriter.CreateWaveFile16(outputPath, samples);
    }

    private static void WriteCutWav(
        string inputPath,
        string outputPath,
        AudioCutSettings settings,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var reader = AudioInput.Open(inputPath, cancellationToken);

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

using FFMpegCore;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Applies tempo/pitch/volume/bass effects and audio cuts, and encodes MP3/WAV outputs.
/// Tempo and pitch are independent.
/// </summary>
public static class AudioProcessor
{
    public const double MinTempo = 0.1;
    public const double MaxTempo = 2.0;
    public const double MinPitch = 0.1;
    public const double MaxPitch = 2.0;
    public const double MinVolume = 0.0;
    public const double MaxVolume = 10.0;
    public const double MinBassGainDb = -10.0;
    public const double MaxBassGainDb = 10.0;
    public const double MinQuality = 0.25;
    public const double MaxQuality = 1.0;
    public const int MinMp3BitrateKbps = 64;
    public const int MaxMp3BitrateKbps = 320;
    public const int DefaultMp3BitrateKbps = 192;

    /// <summary>Valid MPEG-1 / MPEG-2 / MPEG-2.5 Layer III sample rates, descending.</summary>
    private static readonly int[] MpegSampleRates = [48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000];

    /// <summary>
    /// Snaps a scaled target sample rate to the nearest valid MPEG Layer III rate
    /// (at or below <paramref name="sourceSampleRateHz"/>) so LAME never inserts an
    /// uncontrolled second resample stage.
    /// </summary>
    public static int SnapToMpegSampleRate(int targetSampleRateHz, int sourceSampleRateHz)
    {
        var ceiling = Math.Max(8000, sourceSampleRateHz);
        var clamped = Math.Clamp(targetSampleRateHz, 8000, ceiling);

        var best = 8000;
        var bestDistance = int.MaxValue;

        foreach (var candidate in MpegSampleRates)
        {
            if (candidate > ceiling)
            {
                continue;
            }

            var distance = Math.Abs(candidate - clamped);
            if (distance == 0)
            {
                return candidate;
            }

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

    public static Task ApplyEffectsAsync(
        string inputPath,
        string outputPath,
        AudioEffectsSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(settings);

        var snapshot = settings.Normalized();

        return RenderToOutputAsync(
            inputPath,
            outputPath,
            tempPrefix: "soundchanger",
            mp3BitrateKbps: snapshot.Mp3BitrateKbps,
            (reader, wavPath, ct) => WriteEffectsWav(reader, wavPath, snapshot, ct),
            cancellationToken);
    }

    public static Task ConvertToMp3Async(
        string inputPath,
        string outputPath,
        int bitrateKbps = DefaultMp3BitrateKbps,
        CancellationToken cancellationToken = default) =>
        ConvertToMp3Async(inputPath, outputPath, bitrateKbps, channels: null, cancellationToken);

    public static async Task ConvertToMp3Async(
        string inputPath,
        string outputPath,
        int bitrateKbps,
        int? channels,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException($"Audio file '{inputPath}' was not found.", inputPath);
        }

        var normalizedBitrate = Math.Clamp(bitrateKbps, MinMp3BitrateKbps, MaxMp3BitrateKbps);
        var normalizedChannels = channels is > 0 ? Math.Clamp(channels.Value, 1, 2) : 2;

        try
        {
            var converted = await FFMpegArguments
                .FromFileInput(inputPath, options => MediaInspector.ApplySafeInputArguments(options))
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
            StorageFileHelper.TryDeleteFile(outputPath);
            throw;
        }
    }

    public static Task CutAsync(
        string inputPath,
        string outputPath,
        AudioCutSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(settings);

        var snapshot = settings.Normalized();

        if (!double.IsFinite(snapshot.StartSeconds)
            || !double.IsFinite(snapshot.EndSeconds)
            || snapshot.StartSeconds < 0
            || snapshot.EndSeconds <= snapshot.StartSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "The cut range is invalid.");
        }

        return RenderToOutputAsync(
            inputPath,
            outputPath,
            tempPrefix: "soundchanger-cut",
            mp3BitrateKbps: snapshot.Mp3BitrateKbps,
            (reader, wavPath, ct) => WriteCutWav(reader, wavPath, snapshot, ct),
            cancellationToken);
    }

    private static async Task RenderToOutputAsync(
        string inputPath,
        string outputPath,
        string tempPrefix,
        int mp3BitrateKbps,
        Action<AudioInput, string, CancellationToken> writeWav,
        CancellationToken cancellationToken)
    {
        var outputExtension = Path.GetExtension(outputPath).ToLowerInvariant();
        if (outputExtension is not ".wav" and not ".mp3")
        {
            throw new NotSupportedException($"Unsupported output format '{outputExtension}'.");
        }

        var writeMp3 = outputExtension == ".mp3";
        var wavPath = writeMp3
            ? Path.Combine(Path.GetTempPath(), $"{tempPrefix}-{Guid.NewGuid():N}.wav")
            : outputPath;

        try
        {
            using var reader = await AudioInput.OpenAsync(inputPath, cancellationToken).ConfigureAwait(false);
            var channels = reader.WaveFormat.Channels;

            await Task.Run(() => writeWav(reader, wavPath, cancellationToken), cancellationToken)
                      .ConfigureAwait(false);

            if (writeMp3)
            {
                await ConvertToMp3Async(
                    wavPath,
                    outputPath,
                    mp3BitrateKbps,
                    channels,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            StorageFileHelper.TryDeleteFile(outputPath);
            throw;
        }
        finally
        {
            if (writeMp3)
            {
                StorageFileHelper.TryDeleteFile(wavPath);
            }
        }
    }

    private static void WriteEffectsWav(
        AudioInput reader,
        string outputPath,
        AudioEffectsSettings settings,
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

        var bassGainDb = Math.Clamp(settings.BassGainDb, MinBassGainDb, MaxBassGainDb);
        if (Math.Abs(bassGainDb) > 0.05)
        {
            samples = new BassBoostSampleProvider(samples, (float)bassGainDb);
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

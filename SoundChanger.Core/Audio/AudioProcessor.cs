using System.Globalization;
using FFMpegCore;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Applies tempo/pitch/volume/bass effects and audio cuts, and encodes MP3/WAV outputs
/// using streaming PCM pipes with zero intermediate temporary WAV files.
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
    public const double MinLivePreviewFactor = 0.25;
    public static readonly int[] SupportedMp3BitratesKbps = [128, 192, 256, 320];

    /// <summary>Default safety ceiling for FFmpeg <c>-t</c> output duration caps when callers omit explicit limits.</summary>
    public static readonly TimeSpan DefaultMaxOutputDuration = TimeSpan.FromMinutes(60);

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

    public static Task<AudioMediaInfo> ApplyEffectsAsync(
        string inputPath,
        string outputPath,
        AudioEffectsSettings settings,
        AudioProcessingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(settings);

        var snapshot = settings.Normalized();

        return RenderToOutputAsync(
            inputPath,
            outputPath,
            mp3BitrateKbps: snapshot.Mp3BitrateKbps,
            startOffset: null,
            options ?? default,
            buildPipeline: reader => BuildEffectsPipeline(reader, snapshot),
            cancellationToken);
    }

    public static async Task ConvertToMp3Async(
        string inputPath,
        string outputPath,
        int bitrateKbps = DefaultMp3BitrateKbps,
        int? channels = null,
        AudioProcessingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException($"Audio file '{inputPath}' was not found.", inputPath);
        }

        var processingOptions = options ?? default;
        var normalizedBitrate = Math.Clamp(bitrateKbps, MinMp3BitrateKbps, MaxMp3BitrateKbps);
        var normalizedChannels = FfmpegProcessHelper.ClampInternalChannels(
            channels ?? processingOptions.KnownSourceInfo?.Channels);
        var cappedSampleRate = FfmpegProcessHelper.ClampInternalSampleRate(
            processingOptions.KnownSourceInfo?.SampleRateHz);
        var effectiveMaxDuration = processingOptions.MaxOutputDuration is { } d && d > TimeSpan.Zero
            ? d
            : DefaultMaxOutputDuration;
        var effectiveMaxBytes = ResolveMaxMp3Bytes(
            effectiveMaxDuration,
            normalizedBitrate,
            processingOptions.MaxOutputBytes);

        try
        {
            var outputArgs = BuildMp3OutputArgs(
                normalizedBitrate,
                normalizedChannels,
                cappedSampleRate,
                effectiveMaxDuration,
                effectiveMaxBytes,
                includeMapFirstAudio: true);

            var converted = await FFMpegArguments
                .FromFileInput(inputPath, inputOpts => MediaProbe.ApplySafeInputArguments(inputOpts))
                .OutputToFile(outputPath, overwrite: true, outputOpts => outputOpts
                    .WithAudioCodec("libmp3lame")
                    .WithCustomArgument(outputArgs))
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

    public static Task<AudioMediaInfo> CutAsync(
        string inputPath,
        string outputPath,
        AudioCutSettings settings,
        AudioProcessingOptions? options = null,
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

        // For KeepSelection, seek directly to StartSeconds instead of decoding the entire prefix.
        TimeSpan? startOffset = snapshot.Mode == AudioCutMode.KeepSelection && snapshot.StartSeconds > 0
            ? TimeSpan.FromSeconds(snapshot.StartSeconds)
            : null;

        return RenderToOutputAsync(
            inputPath,
            outputPath,
            mp3BitrateKbps: snapshot.Mp3BitrateKbps,
            startOffset: startOffset,
            options ?? default,
            buildPipeline: reader => BuildCutPipeline(reader, snapshot),
            cancellationToken);
    }

    private static async Task<AudioMediaInfo> RenderToOutputAsync(
        string inputPath,
        string outputPath,
        int mp3BitrateKbps,
        TimeSpan? startOffset,
        AudioProcessingOptions options,
        Func<AudioInput, ISampleProvider> buildPipeline,
        CancellationToken cancellationToken)
    {
        var outputExtension = Path.GetExtension(outputPath).ToLowerInvariant();
        if (outputExtension is not ".wav" and not ".mp3")
        {
            throw new NotSupportedException($"Unsupported output format '{outputExtension}'.");
        }

        var writeMp3 = outputExtension == ".mp3";
        var normalizedBitrate = Math.Clamp(mp3BitrateKbps, MinMp3BitrateKbps, MaxMp3BitrateKbps);
        var maxOutputDuration = options.MaxOutputDuration is { } d && d > TimeSpan.Zero
            ? d
            : DefaultMaxOutputDuration;

        try
        {
            using var reader = await AudioInput.OpenAsync(
                inputPath,
                startOffset,
                options.MaxInputDuration,
                options.KnownSourceInfo,
                cancellationToken).ConfigureAwait(false);

            ISampleProvider samples = buildPipeline(reader);
            var counter = new CountingSampleProvider(samples);
            samples = counter;

            samples = new BoundedOutputSampleProvider(
                samples,
                maxOutputDuration,
                writeMp3 ? null : AudioSizeEstimator.MaxSafeWavBytes);

            if (cancellationToken.CanBeCanceled)
            {
                samples = new CancellableSampleProvider(samples, cancellationToken);
            }

            if (writeMp3)
            {
                var channels = FfmpegProcessHelper.ClampInternalChannels(samples.WaveFormat.Channels);
                var effectiveMaxBytes = ResolveMaxMp3Bytes(maxOutputDuration, normalizedBitrate, options.MaxOutputBytes);
                var pipeSource = new SampleProviderPipeSource(samples);
                var outputArgs = BuildMp3OutputArgs(
                    normalizedBitrate,
                    channels,
                    sampleRateHz: null,
                    maxOutputDuration,
                    effectiveMaxBytes,
                    includeMapFirstAudio: false);

                var encoded = await FFMpegArguments
                    .FromPipeInput(pipeSource)
                    .OutputToFile(outputPath, overwrite: true, outputOpts => outputOpts
                        .WithAudioCodec("libmp3lame")
                        .WithCustomArgument(outputArgs))
                    .CancellableThrough(cancellationToken)
                    .ProcessAsynchronously()
                    .ConfigureAwait(false);

                if (!encoded.Success)
                {
                    throw new InvalidOperationException($"FFmpeg could not encode '{outputPath}' to MP3.");
                }
            }
            else
            {
                await Task.Run(() => WaveFileWriter.CreateWaveFile16(outputPath, samples), cancellationToken)
                    .ConfigureAwait(false);
            }

            return counter.MediaInfo;
        }
        catch
        {
            StorageFileHelper.TryDeleteFile(outputPath);
            throw;
        }
    }

    private static ISampleProvider BuildEffectsPipeline(AudioInput reader, AudioEffectsSettings settings)
    {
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
        // volume/bass exports stay loud and clean instead of hard-clipping, and
        // guarantees |x| <= 1 so no separate post-limiter Clamp pass is required.
        return new LimiterSampleProvider(samples);
    }

    private static ISampleProvider BuildCutPipeline(AudioInput reader, AudioCutSettings settings)
    {
        ISampleProvider samples = new AudioCutSampleProvider(
            reader,
            reader.TotalTime,
            settings,
            reader.ActualStartOffset);

        // Equal-power crossfade (cos/sin) can boost correlated signals by up to +3 dB;
        // limit the splice cleanly instead of hard-clipping.
        if (settings.Mode == AudioCutMode.RemoveSelection && settings.CrossfadeSeconds > 0)
        {
            return new LimiterSampleProvider(samples);
        }

        return new ClampingSampleProvider(samples);
    }

    private static string BuildMp3OutputArgs(
        int bitrateKbps,
        int channels,
        int? sampleRateHz,
        TimeSpan maxOutputDuration,
        long maxOutputBytes,
        bool includeMapFirstAudio)
    {
        var mapPart = includeMapFirstAudio ? "-map 0:a:0 " : string.Empty;
        var ratePart = sampleRateHz is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"-ar {sampleRateHz.Value} ")
            : string.Empty;
        // Add a small duration margin (0.5 s) so normal LAME frame rounding/padding does not truncate valid clips.
        var durationCapSeconds = Math.Max(1.0, maxOutputDuration.TotalSeconds + 0.5);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"-vn -sn -dn {mapPart}-ac {channels} {ratePart}-b:a {bitrateKbps}k -t {durationCapSeconds:0.###} -fs {maxOutputBytes}");
    }

    private static long ResolveMaxMp3Bytes(TimeSpan maxOutputDuration, int bitrateKbps, long? explicitLimitBytes)
    {
        // Always include generous headroom for ID3/Xing headers and VBR/CBR frame padding so
        // legitimate exports never hit -fs prematurely, while still capping runaway outputs.
        var estimatedCeiling = AudioSizeEstimator.EstimateBytes(maxOutputDuration, AudioOutputFormat.Mp3, bitrateKbps);
        var durationBasedCap = (long)(estimatedCeiling * 1.25) + 2L * 1024 * 1024;

        if (explicitLimitBytes is > 0)
        {
            return Math.Max(1024 * 1024, Math.Min(explicitLimitBytes.Value, durationBasedCap));
        }

        return durationBasedCap;
    }

    private sealed class BoundedOutputSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly TimeSpan _maxDuration;
        private readonly long _maxFramesByDuration;
        private readonly long? _maxFramesByWavSize;
        private readonly int _channels;
        private long _framesEmitted;

        public BoundedOutputSampleProvider(
            ISampleProvider source,
            TimeSpan maxDuration,
            long? maxWavBytes)
        {
            _source = source;
            _maxDuration = maxDuration;
            _channels = Math.Max(1, source.WaveFormat.Channels);
            var sampleRate = Math.Max(1, source.WaveFormat.SampleRate);
            _maxFramesByDuration = (long)Math.Ceiling((maxDuration.TotalSeconds + 0.5) * sampleRate);

            if (maxWavBytes is > 44)
            {
                _maxFramesByWavSize = (maxWavBytes.Value - 44) / (_channels * sizeof(short));
            }
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public int Read(Span<float> buffer)
        {
            var read = _source.Read(buffer);
            if (read <= 0)
            {
                return read;
            }

            _framesEmitted += read / _channels;

            if (_maxFramesByWavSize is { } wavFrameCap && _framesEmitted > wavFrameCap)
            {
                throw UserFacingException.WavTooLarge(AudioSizeEstimator.MaxSafeWavBytes);
            }

            if (_framesEmitted > _maxFramesByDuration)
            {
                var actual = TimeSpan.FromSeconds((double)_framesEmitted / Math.Max(1, WaveFormat.SampleRate));
                throw UserFacingException.OutputTooLong(actual, _maxDuration);
            }

            return read;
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

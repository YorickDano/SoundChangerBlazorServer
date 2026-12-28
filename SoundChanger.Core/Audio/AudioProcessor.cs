using FFMpegCore;
using FFMpegCore.Exceptions;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Applies tempo/pitch/volume/bass effects and audio cuts, and encodes MP3/WAV outputs
/// using streaming PCM pipes with zero intermediate temporary WAV files.
/// Tempo and pitch are independent. WAV output writes 16-bit PCM without dithering
/// (bit-exact on neutral WAV16 round-trips).
/// </summary>
public static class AudioProcessor
{
    /// <summary>Default safety ceiling for FFmpeg <c>-t</c> output duration caps when callers omit explicit limits.</summary>
    public static readonly TimeSpan DefaultMaxOutputDuration = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Snaps a scaled target sample rate to the nearest valid MPEG Layer III rate
    /// (at or below <paramref name="sourceSampleRateHz"/>) so LAME never inserts an
    /// uncontrolled second resample stage.
    /// </summary>
    public static int SnapToMpegSampleRate(int targetSampleRateHz, int sourceSampleRateHz) =>
        FfmpegProcessHelper.SnapToMpegSampleRate(targetSampleRateHz, sourceSampleRateHz);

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

        var processingOptions = options ?? default;
        if (processingOptions.ExpectedOutputDuration is null
            && processingOptions.KnownSourceInfo is { Duration.Ticks: > 0 } known)
        {
            processingOptions = processingOptions with
            {
                ExpectedOutputDuration = TimeSpan.FromSeconds(known.Duration.TotalSeconds / settings.Tempo)
            };
        }

        return RenderVersionAsync(inputPath, outputPath, [new AudioEdit.Effects(settings)],
            settings.Mp3BitrateKbps, processingOptions, cancellationToken);
    }

    public static async Task<AudioMediaInfo?> ConvertToMp3Async(
        string inputPath,
        string outputPath,
        int bitrateKbps = AudioRanges.DefaultMp3BitrateKbps,
        int? channels = null,
        AudioProcessingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException("Audio file was not found.");
        }

        var processingOptions = options ?? default;
        var normalizedBitrate = AudioRanges.ClampMp3Bitrate(bitrateKbps);
        var normalizedChannels = FfmpegProcessHelper.ClampInternalChannels(
            channels ?? processingOptions.KnownSourceInfo?.Channels);
        var mp3SampleRate = FfmpegProcessHelper.ResolveMp3SampleRate(
            processingOptions.KnownSourceInfo?.SampleRateHz);
        var effectiveBitrate = AudioRanges.EffectiveMp3BitrateKbps(normalizedBitrate, mp3SampleRate ?? 0);
        var effectiveMaxDuration = processingOptions.MaxOutputDuration is { } d && d > TimeSpan.Zero
            ? d
            : DefaultMaxOutputDuration;
        var effectiveMaxBytes = ResolveMaxMp3Bytes(
            effectiveMaxDuration,
            normalizedBitrate,
            mp3SampleRate,
            processingOptions.MaxOutputBytes);

        var expectedDuration = processingOptions.ExpectedOutputDuration
            ?? (processingOptions.KnownSourceInfo is { Duration.Ticks: > 0 } knownDuration ? knownDuration.Duration : (TimeSpan?)null);

        var encoding = new Mp3Encoding(effectiveBitrate, normalizedChannels, mp3SampleRate,
            effectiveMaxDuration, effectiveMaxBytes, MapFirstAudio: true);
        using var coverFile = Mp3CoverFile.TryCreate(processingOptions.Cover, processingOptions.Logger);
        var processor = BuildConvertToMp3Arguments(inputPath, outputPath, encoding, coverFile?.Path);
        await RunMp3EncoderAsync(
                processor,
                expectedDuration,
                processingOptions.Progress,
                stage: AudioJobStages.ConvertingToMp3,
                cancellationToken)
            .ConfigureAwait(false);

        return processingOptions.KnownSourceInfo is { Duration.Ticks: > 0 } known
            ? new AudioMediaInfo(
                known.Duration,
                mp3SampleRate ?? known.SampleRateHz,
                normalizedChannels)
            : null;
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

        return RenderVersionAsync(inputPath, outputPath, [new AudioEdit.Cut(settings, TimeSpan.Zero)],
            settings.Mp3BitrateKbps, options ?? default, cancellationToken);
    }

    /// <summary>Decode once, replay committed edits as floating point PCM, then encode only the requested file.</summary>
    internal static async Task<AudioMediaInfo> RenderVersionAsync(
        string inputPath,
        string outputPath,
        IReadOnlyList<AudioEdit> edits,
        int bitrateKbps,
        AudioProcessingOptions options,
        CancellationToken cancellationToken)
    {
        // Only a leading trim can seek the decoder. Later trims use their own edited timeline.
        TimeSpan? startOffset = edits[0] is AudioEdit.Cut
            { Settings: { Mode: AudioCutMode.KeepSelection, StartSeconds: > 0 } trim }
            ? TimeSpan.FromSeconds(trim.StartSeconds)
            : null;

        var outputExtension = Path.GetExtension(outputPath).ToLowerInvariant();
        if (outputExtension is not ".wav" and not ".mp3")
        {
            throw new NotSupportedException($"Unsupported output format '{outputExtension}'.");
        }

        var writeMp3 = outputExtension == ".mp3";
        var normalizedBitrate = AudioRanges.ClampMp3Bitrate(bitrateKbps);
        var maxOutputDuration = options.MaxOutputDuration is { } d && d > TimeSpan.Zero
            ? d
            : DefaultMaxOutputDuration;

        using var reader = await AudioInput.OpenAsync(
            inputPath,
            startOffset,
            options.MaxInputDuration,
            options.KnownSourceInfo,
            cancellationToken).ConfigureAwait(false);

        var expectedDuration = options.ExpectedOutputDuration is { Ticks: > 0 } explicitDuration
            ? explicitDuration
            : reader.TotalTime > TimeSpan.Zero
                ? reader.TotalTime
                : (TimeSpan?)null;

        var wavStage = edits[^1] is AudioEdit.Cut ? AudioJobStages.CuttingWav : AudioJobStages.RenderingWav;
        var wavProgress = !writeMp3
            ? CreateProgressCallback(options.Progress, expectedDuration, wavStage)
            : null;

        var samples = BuildVersionPipeline(reader, edits);
        var guard = new OutputGuardSampleProvider(
            samples,
            maxOutputDuration,
            writeMp3 ? null : AudioSizeEstimator.MaxSafeWavBytes,
            wavProgress,
            cancellationToken);

        var channels = FfmpegProcessHelper.ClampInternalChannels(guard.WaveFormat.Channels);
        var mp3SampleRate = FfmpegProcessHelper.ResolveMp3SampleRate(guard.WaveFormat.SampleRate);

        if (writeMp3)
        {
            var effectiveBitrate = AudioRanges.EffectiveMp3BitrateKbps(normalizedBitrate, mp3SampleRate ?? 0);
            var effectiveMaxBytes = ResolveMaxMp3Bytes(maxOutputDuration, normalizedBitrate, mp3SampleRate, options.MaxOutputBytes);
            var pipeSource = new SampleProviderPipeSource(guard);
            var input = FFMpegArguments.FromPipeInput(pipeSource);
            var encoding = new Mp3Encoding(effectiveBitrate, channels, mp3SampleRate,
                maxOutputDuration, effectiveMaxBytes, MapFirstAudio: false);
            using var coverFile = Mp3CoverFile.TryCreate(options.Cover, options.Logger);
            var processor = BuildMp3EncoderProcessor(input, outputPath, encoding, coverFile?.Path);
            await RunMp3EncoderAsync(
                    processor,
                    expectedDuration,
                    options.Progress,
                    AudioJobStages.EncodingMp3,
                    cancellationToken)
                .ConfigureAwait(false);

            if (pipeSource.DownstreamClosedEarly)
            {
                throw guard.Duration > maxOutputDuration
                    ? UserFacingException.OutputTooLong(guard.Duration, maxOutputDuration)
                    : new UserFacingException("The encoded MP3 output exceeded the allowed size limit.");
            }
        }
        else
        {
            await Task.Run(() => Pcm16WaveWriter.Write(outputPath, guard), cancellationToken)
                .ConfigureAwait(false);
        }

        return writeMp3
            ? guard.MediaInfo with
            {
                SampleRateHz = mp3SampleRate ?? guard.MediaInfo.SampleRateHz,
                Channels = channels
            }
            : guard.MediaInfo;
    }

    private static ISampleProvider BuildVersionPipeline(
        AudioInput reader, IReadOnlyList<AudioEdit> edits)
    {
        ISampleProvider samples = reader;
        for (var i = 0; i < edits.Count; i++)
        {
            samples = edits[i] switch
            {
                AudioEdit.Effects effect => BuildEffectsPipeline(samples, effect.Settings),
                AudioEdit.Cut cut => new AudioCutSampleProvider(
                    samples, i == 0 ? reader.TotalTime : cut.InputDuration, cut.Settings,
                    i == 0 ? reader.ActualStartOffset : TimeSpan.Zero),
                _ => throw new InvalidOperationException("Unknown audio edit.")
            };
        }

        return samples;
    }

    internal static ISampleProvider BuildEffectsPipeline(ISampleProvider source, AudioEffectsSettings settings)
    {
        var sourceFormat = source.WaveFormat;
        var samples = source;

        // SoundTouch requires 32-bit IEEE float input. AudioInput always supplies it.
        // AudioEffectsSettings normalizes values on construction, so values are already in range.
        if (!AudioRanges.IsNeutralFactor(settings.Tempo) || !AudioRanges.IsNeutralFactor(settings.Pitch))
        {
            samples = new SoundTouchSampleProvider(samples)
            {
                Tempo = settings.Tempo,
                Pitch = settings.Pitch
            };
        }

        if (!AudioRanges.IsNeutralBass(settings.BassGainDb))
        {
            samples = new BassBoostSampleProvider(samples, (float)settings.BassGainDb);
        }

        if (!AudioRanges.IsNeutralFactor(settings.Volume))
        {
            samples = new VolumeSampleProvider(samples) { Volume = (float)settings.Volume };
        }

        // Quality below 1.0 lowers the output sample rate, snapped to valid MPEG Layer III rates.
        var targetSampleRate = AudioRanges.ResolveOutputSampleRate(sourceFormat.SampleRate, settings.Quality);
        if (targetSampleRate >= MediaProbe.MinInternalSampleRateHz && targetSampleRate < sourceFormat.SampleRate)
        {
            samples = new WdlResamplingSampleProvider(samples, targetSampleRate);
        }

        // Any active stage (SoundTouch/biquad/resampler can overshoot even on cut) -> limiter.
        return ReferenceEquals(samples, source) ? source : new LimiterSampleProvider(samples);
    }

    internal static FFMpegArgumentProcessor BuildConvertToMp3Arguments(
        string inputPath,
        string outputPath,
        Mp3Encoding encoding,
        string? coverPath = null)
    {
        var input = FFMpegArguments.FromFileInput(inputPath, o => o.WithCustomArgument(MediaProbe.SafeInputArgs));
        return BuildMp3EncoderProcessor(input, outputPath, encoding, coverPath);
    }

    private static FFMpegArgumentProcessor BuildMp3EncoderProcessor(
        FFMpegArguments input,
        string outputPath,
        Mp3Encoding encoding,
        string? coverPath)
    {
        if (coverPath is not null)
        {
            input = input.AddFileInput(coverPath, verifyExists: true, o =>
                o.WithCustomArgument(Mp3Encoding.CoverInputArgs));
        }

        var outputArgs = encoding.BuildOutputArgs(includeCover: coverPath is not null);
        return input.OutputToFile(outputPath, overwrite: true, outputOpts => outputOpts
            .WithAudioCodec("libmp3lame")
            .WithCustomArgument(outputArgs));
    }

    private static async Task RunMp3EncoderAsync(
        FFMpegArgumentProcessor processor,
        TimeSpan? expectedDuration,
        IProgress<AudioJobProgress>? progress,
        string stage,
        CancellationToken ct)
    {
        processor = processor.CancellableThrough(ct);

        var onProgress = CreateProgressCallback(progress, expectedDuration, stage);
        if (onProgress is not null)
        {
            processor = processor.NotifyOnProgress(onProgress);
        }

        try
        {
            await processor.ProcessAsynchronously(throwOnError: true).ConfigureAwait(false);
        }
        catch (FFMpegProcessException ex)
        {
            // The original exception embeds raw stderr. Keep only the exit code and digest.
            throw EncodingFailure(ex.Result);
        }
        catch (FFMpegException)
        {
            throw new InvalidOperationException("FFmpeg could not encode MP3.");
        }
    }

    private static InvalidOperationException EncodingFailure(FFMpegResult result) =>
        new($"FFmpeg failed (exit {result.ExitCode}, stderr: {LogRedaction.Summarize(string.Join('\n', result.StandardError))})");

    internal static Action<TimeSpan>? CreateProgressCallback(
        IProgress<AudioJobProgress>? progress,
        TimeSpan? expectedDuration,
        string stage)
    {
        if (progress is null)
        {
            return null;
        }

        if (expectedDuration is not { TotalSeconds: > 0 } total)
        {
            progress.Report(new AudioJobProgress(null, null, stage));
            return null;
        }

        progress.Report(new AudioJobProgress(0, null, stage));
        var estimator = new ProgressEtaEstimator();
        return processed =>
        {
            if (processed <= TimeSpan.Zero)
            {
                return;
            }

            var fraction = Math.Clamp(processed.TotalSeconds / total.TotalSeconds, 0.0, 0.99);
            progress.Report(new AudioJobProgress(
                fraction * 100.0,
                estimator.Estimate(fraction),
                stage));
        };
    }

    private static long ResolveMaxMp3Bytes(
        TimeSpan maxOutputDuration,
        int bitrateKbps,
        int? sampleRateHz,
        long? explicitLimitBytes)
    {
        // Always include generous headroom for ID3/Xing headers and VBR/CBR frame padding so
        // legitimate exports never hit -fs prematurely, while still capping runaway outputs.
        var estimatedCeiling = AudioSizeEstimator.EstimateBytes(
            maxOutputDuration,
            AudioOutputFormat.Mp3,
            bitrateKbps,
            sampleRateHz: sampleRateHz);
        var durationBasedCap = (long)(estimatedCeiling * 1.25) + 2L * 1024 * 1024;

        if (explicitLimitBytes is > 0)
        {
            return Math.Max(1024 * 1024, Math.Min(explicitLimitBytes.Value, durationBasedCap));
        }

        return durationBasedCap;
    }
}

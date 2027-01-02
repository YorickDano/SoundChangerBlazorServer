using SoundChanger.Core.Models;

namespace SoundChanger.Core.Audio;

/// <summary>
/// Single source of truth for audio effect, cutter, and export encoding ranges and defaults.
/// </summary>
public static class AudioRanges
{
    public const double MinTempo = 0.1;
    public const double MaxTempo = 2.0;
    public const double DefaultTempo = 1.0;

    public const double MinPitch = 0.1;
    public const double MaxPitch = 2.0;
    public const double DefaultPitch = 1.0;

    public const int MinPitchSemitones = -12;
    public const int MaxPitchSemitones = 12;
    public const int DefaultPitchSemitones = 0;

    public static double SemitonesToPitchRatio(double semitones)
    {
        if (!double.IsFinite(semitones))
        {
            return DefaultPitch;
        }

        var clamped = Math.Clamp(semitones, MinPitchSemitones, MaxPitchSemitones);
        if (Math.Abs(clamped) < NeutralEpsilon)
        {
            return DefaultPitch;
        }

        return Math.Clamp(Math.Round(Math.Pow(2.0, clamped / 12.0), 4), MinPitch, MaxPitch);
    }

    public static double PitchRatioToSemitones(double ratio)
    {
        if (!double.IsFinite(ratio) || ratio <= 0)
        {
            return DefaultPitchSemitones;
        }

        var semitones = 12.0 * Math.Log2(ratio);
        var clamped = Math.Clamp(semitones, MinPitchSemitones, MaxPitchSemitones);
        return Math.Abs(clamped) < 0.01 ? 0.0 : Math.Round(clamped, 2);
    }

    public const double MinVolume = 0.0;
    public const double MinVolumeDb = -30.0;
    public const double MaxVolumeDb = 30.0;
    public const double MaxNormalizedVolumeDb = 6.0;
    public const double DefaultVolumeDb = 0.0;
    public const double MaxVolume = 31.6228; // +30 dB (10^(30/20))
    public const double MaxNormalizedVolume = 2.0; // ~+6 dB
    public const double DefaultVolume = 1.0;

    public static double VolumeDbToLinear(double db)
    {
        if (!double.IsFinite(db))
        {
            return DefaultVolume;
        }

        var clamped = Math.Clamp(db, MinVolumeDb, MaxVolumeDb);
        if (Math.Abs(clamped) < NeutralBassDb)
        {
            return DefaultVolume;
        }

        return Math.Clamp(Math.Round(Math.Pow(10.0, clamped / 20.0), 4), MinVolume, MaxVolume);
    }

    public static double LinearToVolumeDb(double linear)
    {
        if (!double.IsFinite(linear))
        {
            return DefaultVolumeDb;
        }

        if (linear <= 0.0)
        {
            return MinVolumeDb;
        }

        var db = 20.0 * Math.Log10(linear);
        var clamped = Math.Clamp(db, MinVolumeDb, MaxVolumeDb);
        return Math.Abs(clamped) < NeutralBassDb ? DefaultVolumeDb : Math.Round(clamped, 1);
    }

    public const double MinBassGainDb = -10.0;
    public const double MaxBassGainDb = 10.0;
    public const double DefaultBassGainDb = 0.0;

    public const double MinQuality = 0.25;
    public const double MaxQuality = 1.0;
    public const double DefaultQuality = 1.0;

    public const double NeutralEpsilon = 0.0001;
    public const double NeutralBassDb = 0.05;
    public const double NeutralQualityThreshold = 0.999;

    public static bool IsNeutralFactor(double value) => Math.Abs(value - 1.0) < NeutralEpsilon;
    public static bool IsNeutralBass(double gainDb) => Math.Abs(gainDb) <= NeutralBassDb;
    public static bool IsNeutralQuality(double quality) => quality >= NeutralQualityThreshold;

    public const int MinMp3BitrateKbps = 128;
    public const int MaxMp3BitrateKbps = 320;
    public const int DefaultMp3BitrateKbps = 192;
    public const int MaxM4aBitrateKbps = 256;
    public const int MaxOpusMonoBitrateKbps = 256;

    public const double MinLivePreviewFactor = 0.25;

    public const double MaxFadeSeconds = 10.0;
    public const double MaxCrossfadeSeconds = 5.0;
    public const double MinSelectionSeconds = 0.1;

    public static readonly int[] SupportedMp3BitratesKbps = [128, 192, 256, 320];

    private static readonly int[] M4aBitratesKbps = [128, 192, MaxM4aBitrateKbps];

    public static IReadOnlyList<int> SupportedBitratesKbps(AudioOutputFormat format) =>
        format == AudioOutputFormat.M4a ? M4aBitratesKbps : SupportedMp3BitratesKbps;

    public static int ClampExportBitrate(AudioOutputFormat format, int bitrateKbps) =>
        Math.Clamp(bitrateKbps, MinMp3BitrateKbps, format == AudioOutputFormat.M4a ? MaxM4aBitrateKbps : MaxMp3BitrateKbps);

    public static double Normalize(double value, double min, double max, double fallback, int digits) =>
        double.IsFinite(value)
            ? Math.Round(Math.Clamp(value, min, max), digits)
            : fallback;

    public static int ClampMp3Bitrate(int bitrateKbps) =>
        Math.Clamp(bitrateKbps, MinMp3BitrateKbps, MaxMp3BitrateKbps);

    /// <summary>
    /// Resolves the output sample rate after applying Studio <c>Quality</c> scaling,
    /// snapped to a valid MPEG Layer III sample rate (never upsampling above the source).
    /// </summary>
    public static int ResolveOutputSampleRate(int sourceSampleRateHz, double quality)
    {
        if (sourceSampleRateHz <= 0)
        {
            return 0;
        }

        var clampedQuality = double.IsFinite(quality)
            ? Math.Clamp(quality, MinQuality, MaxQuality)
            : DefaultQuality;
        if (IsNeutralQuality(clampedQuality))
        {
            return sourceSampleRateHz;
        }

        var rawTargetRate = (int)Math.Round(sourceSampleRateHz * clampedQuality);
        var snapped = FfmpegProcessHelper.SnapToMpegSampleRate(rawTargetRate, sourceSampleRateHz);
        return snapped >= MediaProbe.MinInternalSampleRateHz && snapped < sourceSampleRateHz
            ? snapped
            : sourceSampleRateHz;
    }

    /// <summary>
    /// Returns the actual MP3 bitrate libmp3lame can encode at <paramref name="outputSampleRateHz"/>:
    /// MPEG-2.5 (&lt;= 12 kHz) caps at 64 kbps, MPEG-2 (&lt;= 24 kHz) caps at 160 kbps,
    /// and MPEG-1 (&gt; 24 kHz, or unknown rate 0) allows the full clamped bitrate.
    /// </summary>
    public static int EffectiveMp3BitrateKbps(int requestedBitrateKbps, int outputSampleRateHz)
    {
        var clamped = ClampMp3Bitrate(requestedBitrateKbps);
        if (outputSampleRateHz <= 0)
        {
            return clamped;
        }

        if (outputSampleRateHz <= 12_000)
        {
            return Math.Min(clamped, 64);
        }

        if (outputSampleRateHz <= 24_000)
        {
            return Math.Min(clamped, 160);
        }

        return clamped;
    }

    /// <summary>
    /// Resolves the actual MP3 bitrate libmp3lame will encode for a source at
    /// <paramref name="sourceSampleRateHz"/> with optional <paramref name="quality"/> scaling,
    /// clamping to the internal 8–48 kHz range and snapping to a valid MPEG Layer III rate
    /// identically to <see cref="AudioProcessor"/>.
    /// </summary>
    public static int ResolveEffectiveMp3BitrateKbps(
        int requestedBitrateKbps,
        int? sourceSampleRateHz,
        double quality = DefaultQuality)
    {
        if (FfmpegProcessHelper.ClampInternalSampleRate(sourceSampleRateHz) is not { } clampedRate)
        {
            return ClampMp3Bitrate(requestedBitrateKbps);
        }

        var resampledRate = ResolveOutputSampleRate(clampedRate, quality);
        var mp3SampleRate = FfmpegProcessHelper.ResolveMp3SampleRate(resampledRate) ?? resampledRate;
        return EffectiveMp3BitrateKbps(requestedBitrateKbps, mp3SampleRate);
    }

    /// <summary>
    /// Returns <see langword="true"/> when size estimation or encoder bitrate capping needs the
    /// source channel count (PCM/FLAC sizing, AAC frame limit and Opus mono cap).
    /// </summary>
    public static bool RequiresChannelCount(AudioOutputFormat format) =>
        !format.IsLossy() || format is AudioOutputFormat.Opus or AudioOutputFormat.M4a;

    // AAC-LC allows 6144 bits per channel per 1024-sample frame. This bounds the
    // audio payload for preflight, but cannot predict the final average bitrate.
    internal static int AacPayloadLimitBps(int sampleRateHz, int channels) =>
        6 * sampleRateHz * channels;

    internal static int AverageFileBitrateKbps(long bytes, TimeSpan duration) =>
        Math.Max(1, (int)Math.Round(bytes * 8d / 1000 / duration.TotalSeconds));

    /// <summary>
    /// Returns the actual bitrate an encoder accepts for <paramref name="format"/> at the given
    /// output sample rate and channel count (0 for lossless formats; libopus mono caps at 256 kbps).
    /// </summary>
    public static int EffectiveBitrateKbps(
        AudioOutputFormat format,
        int requestedBitrateKbps,
        int outputSampleRateHz,
        int channels) => format switch
    {
        AudioOutputFormat.Mp3 => EffectiveMp3BitrateKbps(requestedBitrateKbps, outputSampleRateHz),
        AudioOutputFormat.Opus => channels == 1
            ? Math.Min(ClampMp3Bitrate(requestedBitrateKbps), MaxOpusMonoBitrateKbps)
            : ClampMp3Bitrate(requestedBitrateKbps),
        AudioOutputFormat.M4a => ClampExportBitrate(format, requestedBitrateKbps),
        _ => 0
    };

    /// <summary>
    /// Resolves the effective export bitrate for <paramref name="format"/> from source metadata.
    /// </summary>
    public static int ResolveEffectiveBitrateKbps(
        AudioOutputFormat format,
        int requestedBitrateKbps,
        int? sourceSampleRateHz,
        int? channels = null,
        double quality = DefaultQuality) => format switch
    {
        AudioOutputFormat.Mp3 => ResolveEffectiveMp3BitrateKbps(requestedBitrateKbps, sourceSampleRateHz, quality),
        AudioOutputFormat.Opus => EffectiveBitrateKbps(
            AudioOutputFormat.Opus,
            requestedBitrateKbps,
            outputSampleRateHz: 0,
            FfmpegProcessHelper.ClampInternalChannels(channels)),
        AudioOutputFormat.M4a => ClampExportBitrate(format, requestedBitrateKbps),
        _ => 0
    };
}

namespace SoundChanger.Core.Audio;

/// <summary>
/// Single source of truth for audio effect, cutter, and MP3 encoding ranges and defaults.
/// </summary>
public static class AudioRanges
{
    public const double MinTempo = 0.1;
    public const double MaxTempo = 2.0;
    public const double DefaultTempo = 1.0;

    public const double MinPitch = 0.1;
    public const double MaxPitch = 2.0;
    public const double DefaultPitch = 1.0;

    public const double MinVolume = 0.0;
    public const double MaxVolume = 10.0;
    public const double DefaultVolume = 1.0;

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

    public const double MinLivePreviewFactor = 0.25;

    public const double MaxFadeSeconds = 10.0;
    public const double MaxCrossfadeSeconds = 5.0;
    public const double MinSelectionSeconds = 0.1;

    public static readonly int[] SupportedMp3BitratesKbps = [128, 192, 256, 320];

    public static int ClampMp3Bitrate(int bitrateKbps) =>
        Math.Clamp(bitrateKbps, MinMp3BitrateKbps, MaxMp3BitrateKbps);
}

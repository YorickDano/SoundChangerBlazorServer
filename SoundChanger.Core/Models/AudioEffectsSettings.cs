using SoundChanger.Core.Audio;

namespace SoundChanger.Core.Models;

/// <summary>
/// Immutable DSP and export parameters for applying Studio effects.
/// Construct via <see cref="Create"/> (or call <see cref="Normalized"/>) for range-clamped values.
/// </summary>
public sealed record AudioEffectsSettings
{
    public static AudioEffectsSettings Default { get; } = new();

    public double Tempo { get; init; } = AudioRanges.DefaultTempo;
    public double Pitch { get; init; } = AudioRanges.DefaultPitch;
    public double Volume { get; init; } = AudioRanges.DefaultVolume;

    /// <summary>Low-shelf bass gain in decibels (-10 dB to +10 dB; 0 dB is flat).</summary>
    public double BassGainDb { get; init; } = AudioRanges.DefaultBassGainDb;

    /// <summary>Output sample-rate scale factor (0.25 to 1.0).</summary>
    public double Quality { get; init; } = AudioRanges.DefaultQuality;

    public AudioOutputFormat OutputFormat { get; init; } = AudioOutputFormat.Mp3;
    public int Mp3BitrateKbps { get; init; } = AudioRanges.DefaultMp3BitrateKbps;

    public static AudioEffectsSettings Create(
        double tempo = AudioRanges.DefaultTempo,
        double pitch = AudioRanges.DefaultPitch,
        double volume = AudioRanges.DefaultVolume,
        double bassGainDb = AudioRanges.DefaultBassGainDb,
        double quality = AudioRanges.DefaultQuality,
        AudioOutputFormat outputFormat = AudioOutputFormat.Mp3,
        int mp3BitrateKbps = AudioRanges.DefaultMp3BitrateKbps) =>
        new()
        {
            Tempo = ClampFinite(tempo, AudioRanges.MinTempo, AudioRanges.MaxTempo, AudioRanges.DefaultTempo, 2),
            Pitch = ClampFinite(pitch, AudioRanges.MinPitch, AudioRanges.MaxPitch, AudioRanges.DefaultPitch, 4),
            Volume = ClampFinite(volume, AudioRanges.MinVolume, AudioRanges.MaxVolume, AudioRanges.DefaultVolume, 2),
            BassGainDb = ClampFinite(bassGainDb, AudioRanges.MinBassGainDb, AudioRanges.MaxBassGainDb, AudioRanges.DefaultBassGainDb, 1),
            Quality = ClampFinite(quality, AudioRanges.MinQuality, AudioRanges.MaxQuality, AudioRanges.DefaultQuality, 2),
            OutputFormat = outputFormat,
            Mp3BitrateKbps = AudioRanges.ClampMp3Bitrate(mp3BitrateKbps)
        };

    public AudioEffectsSettings Normalized() =>
        Create(Tempo, Pitch, Volume, BassGainDb, Quality, OutputFormat, Mp3BitrateKbps);

    public AudioEffectsSettings WithResetEffects() =>
        this with
        {
            Tempo = AudioRanges.DefaultTempo,
            Pitch = AudioRanges.DefaultPitch,
            Volume = AudioRanges.DefaultVolume,
            BassGainDb = AudioRanges.DefaultBassGainDb,
            Quality = AudioRanges.DefaultQuality
        };

    private static double ClampFinite(double value, double min, double max, double fallback, int digits) =>
        double.IsFinite(value)
            ? Math.Round(Math.Clamp(value, min, max), digits)
            : fallback;
}

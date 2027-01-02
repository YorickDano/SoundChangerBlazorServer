using SoundChanger.Core.Audio;

namespace SoundChanger.Core.Models;

/// <summary>
/// Immutable, valid-by-construction DSP and export parameters for applying Studio effects.
/// Property <see langword="init"/> accessors clamp, round, and fall back to defaults on non-finite values.
/// </summary>
public sealed record AudioEffectsSettings
{
    public static AudioEffectsSettings Default { get; } = new();

    public double Tempo
    {
        get;
        init => field = AudioRanges.Normalize(value, AudioRanges.MinTempo, AudioRanges.MaxTempo, AudioRanges.DefaultTempo, 2);
    } = AudioRanges.DefaultTempo;

    public double Pitch
    {
        get;
        init => field = AudioRanges.Normalize(value, AudioRanges.MinPitch, AudioRanges.MaxPitch, AudioRanges.DefaultPitch, 4);
    } = AudioRanges.DefaultPitch;

    public double Volume
    {
        get;
        init => field = AudioRanges.Normalize(value, AudioRanges.MinVolume, AudioRanges.MaxVolume, AudioRanges.DefaultVolume, 4);
    } = AudioRanges.DefaultVolume;

    /// <summary>Low-shelf bass gain in decibels (-10 dB to +10 dB; 0 dB is flat).</summary>
    public double BassGainDb
    {
        get;
        init => field = AudioRanges.Normalize(value, AudioRanges.MinBassGainDb, AudioRanges.MaxBassGainDb, AudioRanges.DefaultBassGainDb, 1);
    } = AudioRanges.DefaultBassGainDb;

    /// <summary>Output sample-rate scale factor (0.25 to 1.0).</summary>
    public double Quality
    {
        get;
        init => field = AudioRanges.Normalize(value, AudioRanges.MinQuality, AudioRanges.MaxQuality, AudioRanges.DefaultQuality, 2);
    } = AudioRanges.DefaultQuality;

    /// <summary>When enabled, export applies two-pass FFmpeg EBU R128 loudness normalization to -14 LUFS.</summary>
    public bool NormalizeLoudness { get; init; }

    public AudioOutputFormat OutputFormat { get; init; } = AudioOutputFormat.Mp3;

    public int Mp3BitrateKbps
    {
        get;
        init => field = AudioRanges.ClampMp3Bitrate(value);
    } = AudioRanges.DefaultMp3BitrateKbps;

    public AudioEffectsSettings WithResetEffects() =>
        this with
        {
            Tempo = AudioRanges.DefaultTempo,
            Pitch = AudioRanges.DefaultPitch,
            Volume = AudioRanges.DefaultVolume,
            BassGainDb = AudioRanges.DefaultBassGainDb,
            Quality = AudioRanges.DefaultQuality,
            NormalizeLoudness = false
        };
}

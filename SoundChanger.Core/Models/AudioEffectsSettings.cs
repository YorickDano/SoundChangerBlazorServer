using SoundChanger.Core.Audio;

namespace SoundChanger.Core.Models;

public sealed class AudioEffectsSettings
{
    public double Tempo { get; set; } = 1.0;
    public double Pitch { get; set; } = 1.0;
    public double Volume { get; set; } = 1.0;

    /// <summary>Low-shelf bass gain in decibels (-10 dB to +10 dB; 0 dB is flat).</summary>
    public double BassGainDb { get; set; } = 0.0;

    /// <summary>Output sample-rate scale factor (0.25 to 1.0).</summary>
    public double Quality { get; set; } = 1.0;

    public AudioOutputFormat OutputFormat { get; set; } = AudioOutputFormat.Mp3;
    public int Mp3BitrateKbps { get; set; } = AudioProcessor.MaxMp3BitrateKbps;

    /// <summary>
    /// Brings the values into the ranges supported by the audio processor.
    /// This is application logic and deliberately lives outside the UI.
    /// </summary>
    public void Normalize()
    {
        Tempo = Math.Round(Math.Clamp(Tempo, AudioProcessor.MinTempo, AudioProcessor.MaxTempo), 2);
        Pitch = Math.Round(Math.Clamp(Pitch, AudioProcessor.MinPitch, AudioProcessor.MaxPitch), 2);
        Volume = Math.Round(Math.Clamp(Volume, AudioProcessor.MinVolume, AudioProcessor.MaxVolume), 2);
        BassGainDb = Math.Round(Math.Clamp(BassGainDb, AudioProcessor.MinBassGainDb, AudioProcessor.MaxBassGainDb), 1);
        Quality = Math.Round(Math.Clamp(Quality, AudioProcessor.MinQuality, AudioProcessor.MaxQuality), 2);
        Mp3BitrateKbps = Math.Clamp(Mp3BitrateKbps, AudioProcessor.MinMp3BitrateKbps, AudioProcessor.MaxMp3BitrateKbps);
    }

    /// <summary>
    /// Returns a normalized snapshot copy so async processing is isolated from
    /// concurrent UI slider mutations.
    /// </summary>
    public AudioEffectsSettings Normalized()
    {
        var copy = new AudioEffectsSettings
        {
            Tempo = Tempo,
            Pitch = Pitch,
            Volume = Volume,
            BassGainDb = BassGainDb,
            Quality = Quality,
            OutputFormat = OutputFormat,
            Mp3BitrateKbps = Mp3BitrateKbps
        };
        copy.Normalize();
        return copy;
    }

    public void ResetEffects()
    {
        Tempo = 1.0;
        Pitch = 1.0;
        Volume = 1.0;
        BassGainDb = 0.0;
        Quality = 1.0;
    }
}

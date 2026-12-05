using SoundChanger.Core.Audio;

namespace SoundChanger.Core.Models;

public class AudioFileChangeSettings
{
    public double Tempo { get; set; } = 1.0;
    public double Pitch { get; set; } = 1.0;
    public double Volume { get; set; } = 1.0;
    public double Bass { get; set; } = 1.0;
    public double Quality { get; set; } = 1.0;
    public AudioOutputFormat OutputFormat { get; set; } = AudioOutputFormat.Mp3;
    public int Mp3Bitrate { get; set; } = AudioProcessor.MaxMp3Bitrate;

    /// <summary>
    /// Brings the values into the ranges supported by the audio processor.
    /// This is application logic and deliberately lives outside the UI.
    /// </summary>
    public void Normalize()
    {
        Tempo = Math.Round(Math.Clamp(Tempo, AudioProcessor.MinTempo, AudioProcessor.MaxTempo), 2);
        Pitch = Math.Round(Math.Clamp(Pitch, AudioProcessor.MinTempo, AudioProcessor.MaxTempo), 2);
        Volume = Math.Round(Math.Clamp(Volume, AudioProcessor.MinVolume, AudioProcessor.MaxVolume), 2);
        Bass = Math.Round(Math.Clamp(Bass, AudioProcessor.MinBass, AudioProcessor.MaxBass), 2);
        Quality = Math.Round(Math.Clamp(Quality, AudioProcessor.MinQuality, AudioProcessor.MaxQuality), 2);
        Mp3Bitrate = Math.Clamp(Mp3Bitrate, AudioProcessor.MinMp3Bitrate, AudioProcessor.MaxMp3Bitrate);
    }

    public void ResetEffects()
    {
        Tempo = 1.0;
        Pitch = 1.0;
        Volume = 1.0;
        Bass = 1.0;
        Quality = 1.0;
    }
}

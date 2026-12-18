using SoundChanger.Core.Audio;

namespace SoundChanger.Core.Models;

/// <summary>
/// Parameters for cutting an audio file, including mode, fades, splice crossfade, and output encoding.
/// </summary>
public sealed class AudioCutSettings
{
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public AudioCutMode Mode { get; set; } = AudioCutMode.KeepSelection;
    public double FadeInSeconds { get; set; }
    public double FadeOutSeconds { get; set; }
    public double CrossfadeSeconds { get; set; }
    public AudioOutputFormat OutputFormat { get; set; } = AudioOutputFormat.Mp3;
    public int Mp3BitrateKbps { get; set; } = AudioProcessor.DefaultMp3BitrateKbps;

    public void Normalize()
    {
        FadeInSeconds = double.IsFinite(FadeInSeconds)
            ? Math.Clamp(FadeInSeconds, 0, AudioCutSampleProvider.MaxFadeSeconds)
            : 0;
        FadeOutSeconds = double.IsFinite(FadeOutSeconds)
            ? Math.Clamp(FadeOutSeconds, 0, AudioCutSampleProvider.MaxFadeSeconds)
            : 0;
        CrossfadeSeconds = double.IsFinite(CrossfadeSeconds)
            ? Math.Clamp(CrossfadeSeconds, 0, AudioCutSampleProvider.MaxCrossfadeSeconds)
            : 0;
        Mp3BitrateKbps = Math.Clamp(Mp3BitrateKbps, AudioProcessor.MinMp3BitrateKbps, AudioProcessor.MaxMp3BitrateKbps);
    }

    /// <summary>
    /// Returns a normalized snapshot copy so async cut jobs are isolated from
    /// concurrent mutations to the caller's settings instance.
    /// </summary>
    public AudioCutSettings Normalized()
    {
        var copy = new AudioCutSettings
        {
            StartSeconds = StartSeconds,
            EndSeconds = EndSeconds,
            Mode = Mode,
            FadeInSeconds = FadeInSeconds,
            FadeOutSeconds = FadeOutSeconds,
            CrossfadeSeconds = CrossfadeSeconds,
            OutputFormat = OutputFormat,
            Mp3BitrateKbps = Mp3BitrateKbps
        };
        copy.Normalize();
        return copy;
    }
}

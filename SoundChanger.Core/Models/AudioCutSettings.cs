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
    public int Mp3Bitrate { get; set; } = AudioProcessor.DefaultMp3Bitrate;
}

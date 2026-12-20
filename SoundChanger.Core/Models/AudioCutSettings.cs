using SoundChanger.Core.Audio;

namespace SoundChanger.Core.Models;

/// <summary>
/// Immutable parameters for cutting an audio file, including mode, fades, splice crossfade, and output encoding.
/// Construct via <see cref="Create"/> (or call <see cref="Normalized"/>) for normalized values.
/// </summary>
public sealed record AudioCutSettings
{
    public double StartSeconds { get; init; }
    public double EndSeconds { get; init; }
    public AudioCutMode Mode { get; init; } = AudioCutMode.KeepSelection;
    public double FadeInSeconds { get; init; }
    public double FadeOutSeconds { get; init; }
    public double CrossfadeSeconds { get; init; }
    public AudioOutputFormat OutputFormat { get; init; } = AudioOutputFormat.Mp3;
    public int Mp3BitrateKbps { get; init; } = AudioRanges.DefaultMp3BitrateKbps;

    public static AudioCutSettings Create(
        double startSeconds,
        double endSeconds,
        AudioCutMode mode = AudioCutMode.KeepSelection,
        double fadeInSeconds = 0,
        double fadeOutSeconds = 0,
        double crossfadeSeconds = 0,
        AudioOutputFormat outputFormat = AudioOutputFormat.Mp3,
        int mp3BitrateKbps = AudioRanges.DefaultMp3BitrateKbps) =>
        new()
        {
            StartSeconds = double.IsFinite(startSeconds) ? Math.Round(startSeconds, 3) : startSeconds,
            EndSeconds = double.IsFinite(endSeconds) ? Math.Round(endSeconds, 3) : endSeconds,
            Mode = mode,
            FadeInSeconds = ClampFinite(fadeInSeconds, 0, AudioRanges.MaxFadeSeconds, 2),
            FadeOutSeconds = ClampFinite(fadeOutSeconds, 0, AudioRanges.MaxFadeSeconds, 2),
            CrossfadeSeconds = mode == AudioCutMode.RemoveSelection
                ? ClampFinite(crossfadeSeconds, 0, AudioRanges.MaxCrossfadeSeconds, 2)
                : 0,
            OutputFormat = outputFormat,
            Mp3BitrateKbps = AudioRanges.ClampMp3Bitrate(mp3BitrateKbps)
        };

    public AudioCutSettings Normalized() =>
        Create(StartSeconds, EndSeconds, Mode, FadeInSeconds, FadeOutSeconds, CrossfadeSeconds, OutputFormat, Mp3BitrateKbps);

    private static double ClampFinite(double value, double min, double max, int digits) =>
        double.IsFinite(value)
            ? Math.Round(Math.Clamp(value, min, max), digits)
            : 0;
}

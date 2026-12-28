using SoundChanger.Core.Audio;

namespace SoundChanger.Core.Models;

/// <summary>
/// Immutable, valid-by-construction parameters for cutting an audio file, including mode, fades,
/// splice crossfade, and output encoding. Times must be finite and non-negative; fades and bitrate
/// clamp automatically in their <see langword="init"/> accessors.
/// </summary>
public sealed record AudioCutSettings
{
    public double StartSeconds
    {
        get;
        init => field = ValidTime(value, nameof(StartSeconds));
    }

    public double EndSeconds
    {
        get;
        init => field = ValidTime(value, nameof(EndSeconds));
    }

    public AudioCutMode Mode { get; init; } = AudioCutMode.KeepSelection;

    public double FadeInSeconds
    {
        get;
        init => field = AudioRanges.Normalize(value, 0, AudioRanges.MaxFadeSeconds, 0, 2);
    }

    public double FadeOutSeconds
    {
        get;
        init => field = AudioRanges.Normalize(value, 0, AudioRanges.MaxFadeSeconds, 0, 2);
    }

    public double CrossfadeSeconds
    {
        get;
        init => field = AudioRanges.Normalize(value, 0, AudioRanges.MaxCrossfadeSeconds, 0, 2);
    }

    public AudioOutputFormat OutputFormat { get; init; } = AudioOutputFormat.Mp3;

    public int Mp3BitrateKbps
    {
        get;
        init => field = AudioRanges.ClampMp3Bitrate(value);
    } = AudioRanges.DefaultMp3BitrateKbps;

    public bool HasValidRange => EndSeconds > StartSeconds;

    private static double ValidTime(double value, string name) =>
        double.IsFinite(value) && value >= 0
            ? Math.Round(value, 3)
            : throw new ArgumentOutOfRangeException(name, "Cut time must be a finite, non-negative number.");
}

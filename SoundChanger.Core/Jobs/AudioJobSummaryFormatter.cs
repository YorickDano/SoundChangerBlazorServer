using System.Globalization;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Jobs;

/// <summary>
/// Builds concise, human-readable summaries describing what a background job
/// is doing and which parameters/output format it uses.
/// </summary>
public static class AudioJobSummaryFormatter
{
    public static string ForYoutubeDownload(string videoId) =>
        $"Audio from YouTube ({videoId})";

    public static string ForEffects(AudioEffectsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var changes = new List<string>(5);
        if (!AudioRanges.IsNeutralFactor(settings.Tempo))
        {
            changes.Add($"Tempo {FormatNumber(settings.Tempo)}x");
        }

        if (!AudioRanges.IsNeutralFactor(settings.Pitch))
        {
            changes.Add($"Pitch {FormatNumber(settings.Pitch)}x");
        }

        if (!AudioRanges.IsNeutralBass(settings.BassGainDb))
        {
            changes.Add($"Bass {FormatSignedDb(settings.BassGainDb)}");
        }

        if (!AudioRanges.IsNeutralFactor(settings.Volume))
        {
            changes.Add($"Vol {FormatNumber(settings.Volume)}x");
        }

        if (!AudioRanges.IsNeutralQuality(settings.Quality))
        {
            changes.Add($"Quality {FormatNumber(settings.Quality)}x");
        }

        var left = changes.Count > 0 ? string.Join(" · ", changes) : "No effect changes";
        return $"{left} → {FormatOutput(settings.OutputFormat, settings.Mp3BitrateKbps)}";
    }

    public static string ForCut(AudioCutSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var action = settings.Mode == AudioCutMode.RemoveSelection ? "Remove" : "Keep";
        var parts = new List<string>(3)
        {
            $"{action} {FormatClock(settings.StartSeconds)}–{FormatClock(settings.EndSeconds)}"
        };

        if (settings.FadeInSeconds > 0 || settings.FadeOutSeconds > 0)
        {
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Fade {settings.FadeInSeconds:0.#}s/{settings.FadeOutSeconds:0.#}s"));
        }

        if (settings.Mode == AudioCutMode.RemoveSelection && settings.CrossfadeSeconds > 0)
        {
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Splice {settings.CrossfadeSeconds:0.##}s"));
        }

        return $"{string.Join(" · ", parts)} → {FormatOutput(settings.OutputFormat, settings.Mp3BitrateKbps)}";
    }

    public static string ForConvertToMp3(AudioFile source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var srcFormat = string.IsNullOrWhiteSpace(source.Extension)
            ? "Audio"
            : source.Extension.TrimStart('.').ToUpperInvariant();
        return $"{srcFormat} → MP3 {AudioRanges.DefaultMp3BitrateKbps}k";
    }

    private static string FormatOutput(AudioOutputFormat format, int bitrateKbps) =>
        format.IsLossy()
            ? string.Create(CultureInfo.InvariantCulture, $"{format.GetDisplayLabel()} {bitrateKbps}k")
            : format.GetDisplayLabel();

    private static string FormatNumber(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string FormatSignedDb(double value)
    {
        var rounded = Math.Round(value, 1);
        if (Math.Abs(rounded) < 0.05)
        {
            return "0 dB";
        }

        var sign = rounded > 0 ? "+" : string.Empty;
        return $"{sign}{rounded.ToString("0.#", CultureInfo.InvariantCulture)} dB";
    }

    private static string FormatClock(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            return "0:00";
        }

        var totalSeconds = (int)Math.Floor(seconds);
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var secs = totalSeconds % 60;

        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{secs:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}:{secs:00}");
    }
}

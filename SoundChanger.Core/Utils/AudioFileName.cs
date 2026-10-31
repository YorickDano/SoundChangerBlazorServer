using SoundChanger.Core.Models;
using System.Globalization;
using System.Text;

namespace SoundChanger.Core.Utils;

/// <summary>
/// Creates safe file names for generated audio files. Keeping this logic in
/// Core makes it reusable and independent of the web UI.
/// </summary>
public static class AudioFileName
{
    public static string ForChange(string? title, AudioFileChangeSettings settings)
    {
        var quality = settings.OutputFormat == AudioOutputFormat.Mp3
            ? $"mp3-{Math.Clamp(settings.Mp3Bitrate, 64, 320)}k"
            : "wav";

        var suffix = FormattableString.Invariant(
            $"T-{settings.Tempo:0.##}_P-{settings.Pitch:0.##}_V-{settings.Volume:0.##}_Q-{settings.Quality:0.##}_{quality}");

        return Build(title, suffix);
    }

    public static string ForMix(string? title) => Build(title, "Mix");

    public static string ForCut(string? title, int startSeconds, int endSeconds) =>
        Build(title, $"Cutter_{startSeconds}_{endSeconds}");

    public static string Sanitize(string? name, int maxLength = 80)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "audio";
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);

        foreach (var c in name.Trim())
        {
            builder.Append(invalidChars.Contains(c) || char.IsControl(c)
                                                  || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|'
                ? '_'
                : c);
        }

        var result = builder.ToString().Trim().TrimEnd('.');

        if (result.Length == 0)
        {
            result = "audio";
        }

        if (result.Length > maxLength)
        {
            result = result[..maxLength].TrimEnd();
        }

        return result;
    }

    private static string Build(string? title, string suffix) =>
        $"{Sanitize(title)} {suffix} {DateTime.Now:yyyy-MM-dd_HH-mm-ss-fff}";
}

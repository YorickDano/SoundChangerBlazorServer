using System.Buffers;
using System.Text;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Utils;

/// <summary>
/// Creates safe file names for generated audio files. Keeping this logic in
/// Core makes it reusable and independent of the web UI.
/// </summary>
public static class AudioFileName
{
    private static readonly SearchValues<char> ForbiddenChars = SearchValues.Create(
        Path.GetInvalidFileNameChars()
            .Concat(['\\', '/', ':', '*', '?', '"', '<', '>', '|'])
            .Distinct()
            .ToArray());

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string ForChange(string? title, AudioFileChangeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var quality = settings.OutputFormat == AudioOutputFormat.Mp3
            ? $"mp3-{Math.Clamp(settings.Mp3Bitrate, AudioProcessor.MinMp3Bitrate, AudioProcessor.MaxMp3Bitrate)}k"
            : "wav";

        var bassPart = Math.Abs(settings.Bass - 1.0) > 0.001
            ? FormattableString.Invariant($"_B-{settings.Bass:0.##}")
            : string.Empty;

        var suffix = FormattableString.Invariant(
            $"T-{settings.Tempo:0.##}_P-{settings.Pitch:0.##}_V-{settings.Volume:0.##}{bassPart}_Q-{settings.Quality:0.##}_{quality}");

        return Build(title, suffix);
    }

    public static string ForCut(string? title, double startSeconds, double endSeconds) =>
        Build(title, FormattableString.Invariant($"Cutter_{startSeconds:0.##}_{endSeconds:0.##}"));

    public static string ForCut(string? title, AudioCutSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var modeTag = settings.Mode == AudioCutMode.RemoveSelection ? "Remove" : "Keep";
        var formatTag = settings.OutputFormat == AudioOutputFormat.Mp3
            ? $"mp3-{Math.Clamp(settings.Mp3Bitrate, AudioProcessor.MinMp3Bitrate, AudioProcessor.MaxMp3Bitrate)}k"
            : "wav";

        var suffix = FormattableString.Invariant(
            $"Cutter_{modeTag}_{settings.StartSeconds:0.##}-{settings.EndSeconds:0.##}_{formatTag}");

        return Build(title, suffix);
    }

    /// <summary>
    /// Returns true when <paramref name="fileName"/> matches the naming marker produced
    /// by <see cref="ForCut(string?, AudioCutSettings)"/> (used until Plan 06 adds CutRegistry).
    /// </summary>
    public static bool IsGeneratedCutFileName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName)
        && fileName.Contains(" Cutter_", StringComparison.OrdinalIgnoreCase);

    public static string Sanitize(string? name, int maxLength = 80)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);

        if (string.IsNullOrWhiteSpace(name))
        {
            name = "audio";
        }

        var trimmed = name.Trim();
        var builder = new StringBuilder(trimmed.Length);

        foreach (var c in trimmed)
        {
            builder.Append(ForbiddenChars.Contains(c) || char.IsControl(c) ? '_' : c);
        }

        var result = builder.ToString().Trim().TrimEnd('.');

        if (result.Length == 0)
        {
            result = "audio";
        }

        if (result.Length > maxLength)
        {
            result = result[..maxLength].TrimEnd().TrimEnd('.');
            if (result.Length == 0)
            {
                result = "audio";
            }
        }

        if (WindowsReservedNames.Contains(result))
        {
            result = result.Length < maxLength ? $"_{result}" : "_audio"[..Math.Min(6, maxLength)];
        }

        return result;
    }

    private static string Build(string? title, string suffix) =>
        $"{Sanitize(title)} {suffix} {DateTime.Now:yyyy-MM-dd_HH-mm-ss-fff}";
}

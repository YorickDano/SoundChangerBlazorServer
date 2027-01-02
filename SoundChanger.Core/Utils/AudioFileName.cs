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

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string ForEffects(string? title, AudioEffectsSettings settings, int? effectiveMp3BitrateKbps = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var bitrate = effectiveMp3BitrateKbps ?? settings.Mp3BitrateKbps;
        var formatTag = FormatTag(settings.OutputFormat, bitrate);

        var bassPart = Math.Abs(settings.BassGainDb) > 0.05
            ? FormattableString.Invariant($"_B-{settings.BassGainDb:+0.##;-0.##;0}dB")
            : string.Empty;

        var normPart = settings.NormalizeLoudness ? "_LUFS-14" : string.Empty;

        var suffix = FormattableString.Invariant(
            $"T-{settings.Tempo:0.##}_P-{settings.Pitch:0.##}_V-{settings.Volume:0.##}{bassPart}_Q-{settings.Quality:0.##}{normPart}_{formatTag}");

        return Build(title, suffix);
    }

    public static string ForCut(string? title, AudioCutSettings settings, int? effectiveMp3BitrateKbps = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var modeTag = settings.Mode == AudioCutMode.RemoveSelection ? "Remove" : "Keep";
        var bitrate = effectiveMp3BitrateKbps ?? settings.Mp3BitrateKbps;
        var formatTag = FormatTag(settings.OutputFormat, bitrate);

        var suffix = FormattableString.Invariant(
            $"Cut_{modeTag}_{settings.StartSeconds:0.##}-{settings.EndSeconds:0.##}_{formatTag}");

        return Build(title, suffix);
    }

    public const int MaxTitleLength = 120;

    public static string ToTitle(string? name, int maxLength = MaxTitleLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);

        if (string.IsNullOrWhiteSpace(name))
        {
            return "Untitled";
        }

        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        var result = builder.ToString().Trim();
        if (result.Length == 0)
        {
            return "Untitled";
        }

        if (result.Length > maxLength)
        {
            var cut = maxLength;
            if (char.IsHighSurrogate(result[cut - 1]))
            {
                cut--;
            }

            result = result[..cut].TrimEnd();
            if (result.Length == 0)
            {
                return "Untitled";
            }
        }

        return result;
    }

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

        var result = TrimTrailingDotsAndWhitespace(builder.ToString().TrimStart());

        if (result.Length == 0)
        {
            result = "audio";
        }

        if (result.Length > maxLength)
        {
            var cut = maxLength;
            if (char.IsHighSurrogate(result[cut - 1]))
            {
                cut--;
            }

            result = TrimTrailingDotsAndWhitespace(result[..cut]);
            if (result.Length == 0)
            {
                result = "audio"[..Math.Min(5, maxLength)];
            }
        }

        if (IsReservedDeviceName(result))
        {
            result = result.Length < maxLength ? $"_{result}" : "_audio"[..Math.Min(6, maxLength)];
        }

        return result;
    }

    private static string TrimTrailingDotsAndWhitespace(string value)
    {
        var end = value.Length;
        while (end > 0 && (value[end - 1] == '.' || char.IsWhiteSpace(value[end - 1])))
        {
            end--;
        }

        return end == value.Length ? value : value[..end];
    }

    private static bool IsReservedDeviceName(string name)
    {
        var dotIndex = name.IndexOf('.');
        var prefix = (dotIndex >= 0 ? name[..dotIndex] : name).Trim();
        return ReservedDeviceNames.Contains(prefix);
    }

    private static string FormatTag(AudioOutputFormat format, int bitrate) =>
        format.IsLossy()
            ? FormattableString.Invariant($"{format.GetFileTag()}-{bitrate}k")
            : format.GetFileTag();

    private static string Build(string? title, string suffix) =>
        $"{Sanitize(title)} {suffix} {DateTime.UtcNow:yyyy-MM-dd_HH-mm-ss-fff}";
}

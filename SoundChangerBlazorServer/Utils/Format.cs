using System.Globalization;

namespace SoundChangerBlazorServer.Utils;

/// <summary>
/// Consolidated UI formatting helpers for audio controls, durations, storage sizes,
/// account avatars, and YouTube metadata.
/// </summary>
public static class Format
{
    public static string Number(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    public static string SliderPercent(double value, double min, double max)
    {
        if (max <= min)
        {
            return "0%";
        }

        var percent = Math.Clamp((value - min) / (max - min) * 100, 0, 100);
        return $"{percent.ToString("0.#", CultureInfo.InvariantCulture)}%";
    }

    /// <summary>
    /// Formats a track duration uniformly as <c>M:SS</c> or <c>H:MM:SS</c>, returning
    /// <paramref name="empty"/> when null or non-positive.
    /// </summary>
    public static string Duration(TimeSpan? duration, string empty = "—")
    {
        if (duration is not { } value || value <= TimeSpan.Zero)
        {
            return empty;
        }

        var totalSeconds = (int)Math.Floor(value.TotalSeconds);
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;

        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}:{seconds:00}");
    }

    public static string ClockWithTenths(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
        {
            return "00:00.0";
        }

        var totalTenths = (long)Math.Round(seconds * 10, MidpointRounding.AwayFromZero);
        var minutes = totalTenths / 600;
        var secs = (totalTenths % 600) / 10;
        var tenths = totalTenths % 10;
        return string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{secs:00}.{tenths}");
    }

    public static double Megabytes(long bytes) => bytes / 1024d / 1024d;

    public static string Size(long bytes) =>
        Megabytes(bytes).ToString("0.#", CultureInfo.InvariantCulture) + " MB";

    public static string WorkspaceStorage(long usedBytes, long quotaBytes) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Megabytes(usedBytes):F1} / {Megabytes(quotaBytes):F0} MB");

    public static string BassDecibels(double bassGainDb)
    {
        var db = Math.Round(bassGainDb, 1);
        if (Math.Abs(db) < 0.05)
        {
            return "0 dB";
        }

        var sign = db > 0 ? "+" : string.Empty;
        return $"{sign}{db.ToString("0.#", CultureInfo.InvariantCulture)} dB";
    }

    public static string Views(long? views)
    {
        if (views is not { } value || value <= 0)
        {
            return string.Empty;
        }

        return value switch
        {
            >= 999_500_000 => $"{Compact(value / 1_000_000_000d)}B views",
            >= 999_500 => $"{Compact(value / 1_000_000d)}M views",
            >= 1_000 => $"{Compact(value / 1_000d)}K views",
            _ => $"{value.ToString("N0", CultureInfo.InvariantCulture)} views"
        };
    }

    public static string PublishedYear(DateTime? publishedAtUtc) =>
        publishedAtUtc is { } value
            ? value.Year.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

    public static string UserInitials(string? displayName, string? email)
    {
        var source = displayName ?? email;
        if (string.IsNullOrWhiteSpace(source))
        {
            return "?";
        }

        var parts = source.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        }

        return char.ToUpperInvariant(source.Trim()[0]).ToString();
    }

    private static string Compact(double value) =>
        value >= 10
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.#", CultureInfo.InvariantCulture);
}

using System.Globalization;

namespace SoundChangerBlazorServer.Utils;

/// <summary>
/// Shared UI formatting helpers for audio metadata and controls.
/// </summary>
public static class AudioFormatting
{
    public static string Number(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    public static string Percent(double value, double min, double max)
    {
        if (max <= min)
        {
            return "0%";
        }

        var percent = Math.Clamp((value - min) / (max - min) * 100, 0, 100);
        return $"{percent.ToString("0.#", CultureInfo.InvariantCulture)}%";
    }

    public static string Duration(TimeSpan duration) =>
        duration > TimeSpan.Zero
            ? $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}"
            : "—";

    public static string ShortDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return "00:00";
        }

        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes:00}:{duration.Seconds:00}";
    }

    public static string Size(long bytes) =>
        (bytes / 1024d / 1024d).ToString("0.#", CultureInfo.InvariantCulture) + " MB";

    public static string Decibels(double bassMultiplier)
    {
        var db = Math.Round((bassMultiplier - 1.0) * 10.0, 1);
        if (Math.Abs(db) < 0.05)
        {
            return "0 dB";
        }

        var sign = db > 0 ? "+" : string.Empty;
        return $"{sign}{db.ToString("0.#", CultureInfo.InvariantCulture)} dB";
    }
}
using System.Globalization;

namespace SoundChangerBlazorServer.Utils;

/// <summary>
/// Shared UI formatting helpers for audio metadata and controls.
/// </summary>
public static class AudioFormatting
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

    public static string CompactDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return "0:00";
        }

        var totalSeconds = (int)Math.Floor(duration.TotalSeconds);
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;

        return hours > 0
            ? $"{hours}:{minutes:00}:{seconds:00}"
            : $"{minutes}:{seconds:00}";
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

    public static string Size(long bytes) =>
        (bytes / 1024d / 1024d).ToString("0.#", CultureInfo.InvariantCulture) + " MB";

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
}

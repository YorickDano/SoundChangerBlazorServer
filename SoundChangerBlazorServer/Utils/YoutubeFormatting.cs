using System.Globalization;

namespace SoundChangerBlazorServer.Utils;

/// <summary>
/// Presentation-only formatting for YouTube metadata.
/// </summary>
public static class YoutubeFormatting
{
    public static string Duration(TimeSpan? duration)
    {
        if (duration is not { } value || value <= TimeSpan.Zero)
        {
            return string.Empty;
        }

        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes}:{value.Seconds:00}";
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

    public static string PublishedYear(DateTime? publishedAtUtc)
    {
        if (publishedAtUtc is not { } value)
        {
            return string.Empty;
        }

        return value.Year.ToString(CultureInfo.InvariantCulture);
    }

    public static string MetaLine(string? channel, TimeSpan? duration, long? views)
    {
        var parts = new[]
        {
            channel,
            Views(views),
            Duration(duration)
        };

        return string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static string Compact(double value) =>
        value >= 10
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.#", CultureInfo.InvariantCulture);
}

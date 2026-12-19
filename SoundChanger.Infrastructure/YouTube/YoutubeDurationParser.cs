using System.Xml;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Parses YouTube Data API ISO 8601 duration strings (e.g. <c>PT4M13S</c>).
/// </summary>
public static class YoutubeDurationParser
{
    public static TimeSpan ParseIsoDuration(string? isoDuration)
    {
        if (string.IsNullOrWhiteSpace(isoDuration))
        {
            return TimeSpan.Zero;
        }

        try
        {
            var parsed = XmlConvert.ToTimeSpan(isoDuration);
            return parsed > TimeSpan.Zero ? parsed : TimeSpan.Zero;
        }
        catch (FormatException)
        {
            return TimeSpan.Zero;
        }
        catch (OverflowException)
        {
            return TimeSpan.Zero;
        }
    }
}

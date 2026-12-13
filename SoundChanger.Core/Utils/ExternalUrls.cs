using System.Globalization;

namespace SoundChanger.Core.Utils;

public static class ExternalUrls
{
    public const string Youtube = "https://www.youtube.com/watch?v={0}";

    public static string YoutubeVideo(string id) =>
        string.Format(CultureInfo.InvariantCulture, Youtube, Uri.EscapeDataString(id ?? string.Empty));
}

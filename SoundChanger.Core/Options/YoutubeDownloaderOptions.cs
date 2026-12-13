namespace SoundChanger.Core.Options;

public sealed class YoutubeDownloaderOptions
{
    public const string SectionName = "YoutubeDownloaderSettings";

    public required string BaseVideoUrl { get; set; }
    public required string BasePlaylistUrl { get; set; }
}

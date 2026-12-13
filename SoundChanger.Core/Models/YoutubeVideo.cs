namespace SoundChanger.Core.Models;

public sealed class YoutubeVideo
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string ThumbnailUrl { get; set; } = string.Empty;
    public string ChannelTitle { get; set; } = string.Empty;
}

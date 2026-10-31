namespace SoundChanger.Core.Models;

public sealed class YoutubeTrack
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ChannelTitle { get; set; } = string.Empty;
    public string? ThumbnailUrl { get; set; }
    public DateTime? PublishedAt { get; set; }
}

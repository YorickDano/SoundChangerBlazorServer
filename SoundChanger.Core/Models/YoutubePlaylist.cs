namespace SoundChanger.Core.Models;

public sealed class YoutubePlaylist
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string ThumbnailUrl { get; set; } = string.Empty;
    public IReadOnlyList<YoutubeVideo> Videos { get; set; } = [];
}

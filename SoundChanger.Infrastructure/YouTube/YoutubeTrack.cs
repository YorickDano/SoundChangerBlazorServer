namespace SoundChanger.Infrastructure.YouTube;

public sealed class YoutubeTrack
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? ChannelId { get; set; }
    public string ChannelTitle { get; set; } = string.Empty;
    public string? ThumbnailUrl { get; set; }
    public string? LargeThumbnailUrl { get; set; }

    public string? GetThumbnailUrl(bool large) =>
        large ? LargeThumbnailUrl ?? ThumbnailUrl : ThumbnailUrl;
    public DateTime? PublishedAtUtc { get; set; }
    public TimeSpan? Duration { get; set; }
    public long? ViewCount { get; set; }

    /// <summary>
    /// YouTube video category ID. "10" is Music. Used to keep liked tracks
    /// limited to music videos instead of every liked video.
    /// </summary>
    public string? CategoryId { get; set; }

    /// <summary>
    /// Returns a new track combining this track's baseline fields with richer
    /// metadata from <paramref name="detail"/>.
    /// </summary>
    public YoutubeTrack MergeWith(YoutubeTrack detail)
    {
        ArgumentNullException.ThrowIfNull(detail);

        return new YoutubeTrack
        {
            Id = Id,
            Title = string.IsNullOrWhiteSpace(detail.Title) ? Title : detail.Title,
            ChannelId = detail.ChannelId ?? ChannelId,
            ChannelTitle = string.IsNullOrWhiteSpace(detail.ChannelTitle)
                ? ChannelTitle
                : detail.ChannelTitle,
            ThumbnailUrl = detail.ThumbnailUrl ?? ThumbnailUrl,
            LargeThumbnailUrl = detail.LargeThumbnailUrl ?? LargeThumbnailUrl,
            PublishedAtUtc = detail.PublishedAtUtc ?? PublishedAtUtc,
            CategoryId = detail.CategoryId ?? CategoryId,
            Duration = detail.Duration ?? Duration,
            ViewCount = detail.ViewCount ?? ViewCount
        };
    }
}

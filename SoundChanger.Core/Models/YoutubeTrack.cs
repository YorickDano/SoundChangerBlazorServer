using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Models;

/// <summary>
/// Immutable YouTube video metadata shared via the public cache. Safe to hand to any user.
/// </summary>
public sealed record YoutubeTrack
{
    public required string Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ChannelTitle { get; init; } = string.Empty;
    public string? ChannelId { get; init; }
    public string? ThumbnailUrl { get; init; }
    public string? LargeThumbnailUrl { get; init; }
    public DateTime? PublishedAtUtc { get; init; }
    public TimeSpan? Duration { get; init; }
    public long? ViewCount { get; init; }

    /// <summary>
    /// YouTube video category ID. "10" is Music. Used to keep liked tracks
    /// limited to music videos instead of every liked video.
    /// </summary>
    public string? CategoryId { get; init; }

    /// <summary>
    /// Live broadcast status (<c>"none"</c>, <c>"live"</c>, <c>"upcoming"</c>) used by the download pre-check.
    /// </summary>
    public string? LiveBroadcastContent { get; init; }

    public bool IsLiveOrUpcoming =>
        !string.IsNullOrEmpty(LiveBroadcastContent)
        && !string.Equals(LiveBroadcastContent, "none", StringComparison.OrdinalIgnoreCase);

    public string Url => YoutubeIds.TryVideoUrl(Id) ?? string.Empty;

    public string? GetThumbnailUrl(bool large) =>
        large ? LargeThumbnailUrl ?? ThumbnailUrl : ThumbnailUrl;
}

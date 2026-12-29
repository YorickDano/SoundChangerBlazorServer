using SoundChanger.Core.Models;

namespace SoundChanger.Tests.Testing.Builders;

internal static class TestYoutubeData
{
    public static YoutubeTrack Track(
        string id = "dQw4w9WgXcQ",
        string? title = null,
        string? channelId = "ch-1",
        string? channelTitle = "Artist",
        string? categoryId = "10",
        TimeSpan? duration = null,
        long? viewCount = null,
        string? thumbnailUrl = null,
        string? largeThumbnailUrl = null,
        DateTime? publishedAtUtc = null,
        string? liveBroadcastContent = null) =>
        new()
        {
            Id = id,
            Title = title ?? $"Track {id}",
            ChannelId = channelId,
            ChannelTitle = channelTitle ?? string.Empty,
            CategoryId = categoryId,
            Duration = duration,
            ViewCount = viewCount,
            ThumbnailUrl = thumbnailUrl,
            LargeThumbnailUrl = largeThumbnailUrl,
            PublishedAtUtc = publishedAtUtc,
            LiveBroadcastContent = liveBroadcastContent
        };
}

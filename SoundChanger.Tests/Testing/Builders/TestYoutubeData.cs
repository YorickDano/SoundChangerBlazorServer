using SoundChanger.Core.Models;
using SoundChanger.Infrastructure.YouTube;

namespace SoundChanger.Tests.Testing.Builders;

internal static class TestYoutubeData
{
    public static YoutubeTrack Track(
        string id = "t1",
        string? title = null,
        string? channelId = "ch-1",
        string? channelTitle = "Artist",
        string categoryId = "10",
        TimeSpan? duration = null,
        long? viewCount = null,
        string? thumbnailUrl = null,
        DateTime? publishedAtUtc = null) =>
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
            PublishedAtUtc = publishedAtUtc
        };

    public static CachedYoutubeTracks Cached(string? nextPageToken = null, params YoutubeTrack[] tracks) =>
        new()
        {
            NextPageToken = nextPageToken,
            Tracks = [.. tracks]
        };

    public static YoutubeVideo Video(
        string id = "dQw4w9WgXcQ",
        string title = "Track",
        string channelTitle = "Artist",
        string thumbnailUrl = "https://example.test/image.jpg") =>
        new()
        {
            Id = id,
            Title = title,
            ChannelTitle = channelTitle,
            ThumbnailUrl = thumbnailUrl
        };
}

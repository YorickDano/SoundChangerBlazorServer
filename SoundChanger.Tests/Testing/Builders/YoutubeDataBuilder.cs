using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;

namespace SoundChanger.Tests.Testing.Builders;

internal static class YoutubeDataBuilder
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
        DateTime? publishedAt = null) =>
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
            PublishedAt = publishedAt
        };

    public static SavedYoutubeTracks Saved(string? nextPageToken = null, params YoutubeTrack[] tracks)
    {
        var saved = new SavedYoutubeTracks { NextPageToken = nextPageToken };
        foreach (var track in tracks)
        {
            saved.Tracks.Add(track);
        }

        return saved;
    }

    public static YoutubeVideo Video(
        string id = "dQw4w9WgXcQ",
        string title = "Track",
        string channelTitle = "Artist",
        string imgUrl = "https://example.test/image.jpg") =>
        new()
        {
            Id = id,
            Title = title,
            ChannelTitle = channelTitle,
            ImgUrl = imgUrl
        };
}

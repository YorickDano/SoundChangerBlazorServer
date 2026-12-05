using System.Text.Json;
using SoundChanger.Core.Models;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Infrastructure;

public class YoutubeTracksStoreTests
{
    [Fact]
    public async Task SaveAndLoad_RoundTripsTracksAndPagingState()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.File("nested"), "youtube-cache.db");
        var store = new YoutubeTracksStore(path);
        var saved = new SavedYoutubeTracks
        {
            NextPageToken = "next",
            Tracks =
            {
                new YoutubeTrack
                {
                    Id = "first",
                    Title = "First title",
                    ChannelTitle = "First channel",
                    ThumbnailUrl = "https://example.com/first.jpg",
                    PublishedAt = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)
                },
                new YoutubeTrack
                {
                    Id = "second",
                    Title = "Second title",
                    ChannelTitle = "Second channel"
                }
            }
        };

        var ct = TestContext.Current.CancellationToken;
        await store.SaveAsync(saved, ct);
        var loaded = await store.LoadAsync(ct);

        Assert.Equal("next", loaded.NextPageToken);
        Assert.Collection(
            loaded.Tracks,
            track =>
            {
                Assert.Equal("first", track.Id);
                Assert.Equal("First title", track.Title);
                Assert.Equal("First channel", track.ChannelTitle);
                Assert.Equal("https://example.com/first.jpg", track.ThumbnailUrl);
                Assert.Equal(
                    new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                    track.PublishedAt);
            },
            track =>
            {
                Assert.Equal("second", track.Id);
                Assert.Null(track.ThumbnailUrl);
                Assert.Null(track.PublishedAt);
            });
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Save_ReplacesPreviouslyCachedTracks()
    {
        using var temp = new TempDirectory();
        var store = new YoutubeTracksStore(temp.File("youtube-cache.db"));

        var ct = TestContext.Current.CancellationToken;
        await store.SaveAsync(new SavedYoutubeTracks
        {
            NextPageToken = "old",
            Tracks =
            {
                new YoutubeTrack { Id = "old", Title = "Old" }
            }
        }, ct);

        await store.SaveAsync(new SavedYoutubeTracks
        {
            NextPageToken = "new",
            Tracks =
            {
                new YoutubeTrack { Id = "new", Title = "New" }
            }
        }, ct);

        var loaded = await store.LoadAsync(ct);

        Assert.Equal("new", loaded.NextPageToken);
        var track = Assert.Single(loaded.Tracks);
        Assert.Equal("new", track.Id);
    }

    [Fact]
    public async Task Load_ReturnsEmptyStateWhenDatabaseIsMissing()
    {
        using var temp = new TempDirectory();
        var store = new YoutubeTracksStore(
            Path.Combine(temp.File("missing"), "youtube-cache.db"));

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Null(loaded.NextPageToken);
        Assert.Empty(loaded.Tracks);
    }

    [Fact]
    public async Task Load_ReturnsEmptyStateWhenDatabaseIsInvalid()
    {
        using var temp = new TempDirectory();
        var path = temp.File("youtube-cache.db");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, "not a sqlite database", ct);
        var store = new YoutubeTracksStore(path);

        var loaded = await store.LoadAsync(ct);

        Assert.Null(loaded.NextPageToken);
        Assert.Empty(loaded.Tracks);
    }

    [Fact]
    public async Task Load_MigratesLegacyJsonCacheAndDeletesIt()
    {
        using var temp = new TempDirectory();
        var databasePath = temp.File("youtube-cache.db");
        var legacyPath = temp.File("youtube-tracks.json");
        var legacy = new SavedYoutubeTracks
        {
            NextPageToken = "legacy-next",
            Tracks =
            {
                new YoutubeTrack
                {
                    Id = "legacy-id",
                    Title = "Legacy title",
                    ChannelTitle = "Legacy channel",
                    ThumbnailUrl = "https://example.com/legacy.jpg",
                    PublishedAt = new DateTime(2023, 5, 6, 7, 8, 9, DateTimeKind.Utc)
                }
            }
        };
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(legacyPath, JsonSerializer.Serialize(legacy), ct);

        var store = new YoutubeTracksStore(databasePath);
        var loaded = await store.LoadAsync(ct);

        Assert.Equal("legacy-next", loaded.NextPageToken);
        var track = Assert.Single(loaded.Tracks);
        Assert.Equal("legacy-id", track.Id);
        Assert.Equal("Legacy title", track.Title);
        Assert.Equal("https://example.com/legacy.jpg", track.ThumbnailUrl);
        Assert.Equal(
            new DateTime(2023, 5, 6, 7, 8, 9, DateTimeKind.Utc),
            track.PublishedAt);
        Assert.True(File.Exists(databasePath));
        Assert.False(File.Exists(legacyPath));
    }

    [Fact]
    public async Task Load_PrefersExistingDatabaseOverLegacyJson()
    {
        using var temp = new TempDirectory();
        var databasePath = temp.File("youtube-cache.db");
        var legacyPath = temp.File("youtube-tracks.json");

        var ct = TestContext.Current.CancellationToken;
        await new YoutubeTracksStore(databasePath).SaveAsync(new SavedYoutubeTracks
        {
            NextPageToken = "database-next",
            Tracks =
            {
                new YoutubeTrack { Id = "database-id", Title = "Database title" }
            }
        }, ct);

        await File.WriteAllTextAsync(
            legacyPath,
            JsonSerializer.Serialize(new SavedYoutubeTracks
            {
                NextPageToken = "legacy-next",
                Tracks =
                {
                    new YoutubeTrack { Id = "legacy-id", Title = "Legacy title" }
                }
            }),
            ct);

        var loaded = await new YoutubeTracksStore(databasePath).LoadAsync(ct);

        Assert.Equal("database-next", loaded.NextPageToken);
        var track = Assert.Single(loaded.Tracks);
        Assert.Equal("database-id", track.Id);
        Assert.False(File.Exists(legacyPath));
    }

    [Fact]
    public async Task Load_KeepsLegacyJsonWhenItIsInvalid()
    {
        using var temp = new TempDirectory();
        var legacyPath = temp.File("youtube-tracks.json");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(legacyPath, "not json", ct);
        var store = new YoutubeTracksStore(temp.File("youtube-cache.db"));

        var loaded = await store.LoadAsync(ct);

        Assert.Empty(loaded.Tracks);
        Assert.True(File.Exists(legacyPath));
    }
}

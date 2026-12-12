using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Persistence)]
public class YoutubeTracksStoreTests
{
    [Fact]
    public async Task SaveAndLoad_RoundTripsTracksAndPagingStatePerUser()
    {
        using var db = new SqliteTestDatabase(Path.Combine("nested", "youtube-cache.db"));
        var store = db.CreateTracksStore();
        var savedA = YoutubeDataBuilder.Saved(
            "next-a",
            YoutubeDataBuilder.Track(
                id: "first",
                title: "First title",
                channelTitle: "First channel",
                thumbnailUrl: "https://example.com/first.jpg",
                publishedAt: new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)),
            YoutubeDataBuilder.Track(
                id: "second",
                title: "Second title",
                channelTitle: "Second channel"));
        var savedB = YoutubeDataBuilder.Saved(
            "next-b",
            YoutubeDataBuilder.Track(id: "b-track", title: "User B Track", channelTitle: "Channel B"));

        var ct = TestContext.Current.CancellationToken;
        await store.SaveAsync("google:user-a", savedA, ct);
        await store.SaveAsync("google:user-b", savedB, ct);

        var loadedA = await store.LoadAsync("google:user-a", ct);
        var loadedB = await store.LoadAsync("google:user-b", ct);

        Assert.Equal("next-a", loadedA.NextPageToken);
        Assert.Collection(
            loadedA.Tracks,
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

        Assert.Equal("next-b", loadedB.NextPageToken);
        var trackB = Assert.Single(loadedB.Tracks);
        Assert.Equal("b-track", trackB.Id);
        Assert.True(File.Exists(db.DatabasePath));
    }

    [Fact]
    public async Task ClearAsync_RemovesOnlyTargetUsersTracks()
    {
        using var db = new SqliteTestDatabase("youtube-cache.db");
        var store = db.CreateTracksStore();
        var ct = TestContext.Current.CancellationToken;

        await store.SaveAsync("google:user-a", YoutubeDataBuilder.Saved("page-a", YoutubeDataBuilder.Track("a1", "A1")), ct);
        await store.SaveAsync("google:user-b", YoutubeDataBuilder.Saved("page-b", YoutubeDataBuilder.Track("b1", "B1")), ct);

        await store.ClearAsync("google:user-a", ct);

        var loadedA = await store.LoadAsync("google:user-a", ct);
        var loadedB = await store.LoadAsync("google:user-b", ct);

        Assert.Empty(loadedA.Tracks);
        Assert.Null(loadedA.NextPageToken);
        Assert.Single(loadedB.Tracks);
        Assert.Equal("page-b", loadedB.NextPageToken);
    }

    [Fact]
    public async Task MigrationFromV3ToV4_DropsUnownedRowsAndSetsVersion4()
    {
        using var db = new SqliteTestDatabase("legacy-v3.db");
        var ct = TestContext.Current.CancellationToken;

        await db.ExecuteSqlAsync("""
            CREATE TABLE YoutubeTracks (Position INTEGER NOT NULL PRIMARY KEY, Id TEXT NOT NULL, Title TEXT NOT NULL, ChannelTitle TEXT NOT NULL);
            CREATE TABLE YoutubeCacheState (Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1), NextPageToken TEXT NULL);
            INSERT INTO YoutubeTracks (Position, Id, Title, ChannelTitle) VALUES (0, 'unowned', 'Old Track', 'Old Channel');
            INSERT INTO YoutubeCacheState (Id, NextPageToken) VALUES (1, 'old-token');
            PRAGMA user_version = 3;
            """, ct);

        var store = db.CreateTracksStore();
        var loaded = await store.LoadAsync("google:first-user", ct);

        Assert.Empty(loaded.Tracks);
        Assert.Null(loaded.NextPageToken);
        Assert.Equal(4, await db.GetUserVersionAsync(ct));
    }

    [Fact]
    public async Task MigrationFromUnversionedV0ToV4_DropsUnownedLegacyTablesAndUpgrades()
    {
        using var db = new SqliteTestDatabase("legacy-v0.db");
        var ct = TestContext.Current.CancellationToken;

        await db.ExecuteSqlAsync("""
            CREATE TABLE YoutubeTracks (Position INTEGER NOT NULL PRIMARY KEY, Id TEXT NOT NULL, Title TEXT NOT NULL, ChannelTitle TEXT NOT NULL);
            CREATE TABLE YoutubeCacheState (Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1), NextPageToken TEXT NULL);
            INSERT INTO YoutubeTracks (Position, Id, Title, ChannelTitle) VALUES (0, 'unowned-v0', 'Old Track', 'Old Channel');
            PRAGMA user_version = 0;
            """, ct);

        var store = db.CreateTracksStore();
        var loaded = await store.LoadAsync("google:first-user", ct);
        Assert.Empty(loaded.Tracks);

        await store.SaveAsync(
            "google:first-user",
            YoutubeDataBuilder.Saved("next", YoutubeDataBuilder.Track("fresh", "Fresh", channelTitle: "Artist")),
            ct);

        var reloaded = await store.LoadAsync("google:first-user", ct);
        Assert.Single(reloaded.Tracks);
    }

    [Fact]
    public async Task Load_ReturnsEmptyStateWhenDatabaseIsInvalid()
    {
        using var db = new SqliteTestDatabase("youtube-cache.db");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(db.DatabasePath, "not a sqlite database", ct);
        var store = db.CreateTracksStore();

        var loaded = await store.LoadAsync("google:u1", ct);

        Assert.Null(loaded.NextPageToken);
        Assert.Empty(loaded.Tracks);
    }

    [Fact]
    public async Task Load_IgnoresLegacyJsonFileWithoutAttributingToUser()
    {
        using var db = new SqliteTestDatabase("youtube-cache.db");
        var ct = TestContext.Current.CancellationToken;
        db.Directory.WriteText("youtube-tracks.json", """{"NextPageToken":"old","Tracks":[{"Id":"old"}]}""");
        var store = db.CreateTracksStore();

        var loaded = await store.LoadAsync("google:u1", ct);

        Assert.Empty(loaded.Tracks);
        Assert.Null(loaded.NextPageToken);
    }
}

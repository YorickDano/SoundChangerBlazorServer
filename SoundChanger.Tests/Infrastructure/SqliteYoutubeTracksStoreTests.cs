using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Persistence)]
public class SqliteYoutubeTracksStoreTests
{
    [Fact]
    public async Task SaveAndLoad_RoundTripsTracksAndPagingStatePerUser()
    {
        using var db = new TestSqliteDatabase(Path.Combine("nested", "youtube-cache.db"));
        var store = db.CreateYoutubeTracksStore();
        var savedA = TestYoutubeData.Cached(
            "next-a",
            TestYoutubeData.Track(
                id: "first",
                title: "First title",
                channelTitle: "First channel",
                thumbnailUrl: "https://example.com/first.jpg",
                publishedAtUtc: new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)),
            TestYoutubeData.Track(
                id: "second",
                title: "Second title",
                channelTitle: "Second channel"));
        var savedB = TestYoutubeData.Cached(
            "next-b",
            TestYoutubeData.Track(id: "b-track", title: "User B Track", channelTitle: "Channel B"));

        var ct = TestContext.Current.CancellationToken;
        var tokens = db.CreateOAuthTokenStore();
        await tokens.StoreTokensAsync("google:user-a", "a", null, DateTimeOffset.UtcNow, null, ct);
        await tokens.StoreTokensAsync("google:user-b", "b", null, DateTimeOffset.UtcNow, null, ct);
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
                    track.PublishedAtUtc);
            },
            track =>
            {
                Assert.Equal("second", track.Id);
                Assert.Null(track.ThumbnailUrl);
                Assert.Null(track.PublishedAtUtc);
            });

        Assert.Equal("next-b", loadedB.NextPageToken);
        var trackB = Assert.Single(loadedB.Tracks);
        Assert.Equal("b-track", trackB.Id);
        Assert.True(File.Exists(db.DatabasePath));
    }

    [Fact]
    public async Task ClearAsync_RemovesOnlyTargetUsersTracks()
    {
        using var db = new TestSqliteDatabase("youtube-cache.db");
        var store = db.CreateYoutubeTracksStore();
        var ct = TestContext.Current.CancellationToken;

        var tokens = db.CreateOAuthTokenStore();
        await tokens.StoreTokensAsync("google:user-a", "a", null, DateTimeOffset.UtcNow, null, ct);
        await tokens.StoreTokensAsync("google:user-b", "b", null, DateTimeOffset.UtcNow, null, ct);
        await store.SaveAsync("google:user-a", TestYoutubeData.Cached("page-a", TestYoutubeData.Track("a1", "A1")), ct);
        await store.SaveAsync("google:user-b", TestYoutubeData.Cached("page-b", TestYoutubeData.Track("b1", "B1")), ct);

        await store.ClearAsync("google:user-a", ct);

        var loadedA = await store.LoadAsync("google:user-a", ct);
        var loadedB = await store.LoadAsync("google:user-b", ct);

        Assert.Empty(loadedA.Tracks);
        Assert.Null(loadedA.NextPageToken);
        Assert.Single(loadedB.Tracks);
        Assert.Equal("page-b", loadedB.NextPageToken);
    }

    [Fact]
    public async Task MigrationFromV3ToV5_DropsUnownedRowsAndSetsCurrentVersion()
    {
        using var db = new TestSqliteDatabase("legacy-v3.db");
        var ct = TestContext.Current.CancellationToken;

        await db.ExecuteSqlAsync("""
            CREATE TABLE YoutubeTracks (Position INTEGER NOT NULL PRIMARY KEY, Id TEXT NOT NULL, Title TEXT NOT NULL, ChannelTitle TEXT NOT NULL);
            CREATE TABLE YoutubeCacheState (Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1), NextPageToken TEXT NULL);
            INSERT INTO YoutubeTracks (Position, Id, Title, ChannelTitle) VALUES (0, 'unowned', 'Old Track', 'Old Channel');
            INSERT INTO YoutubeCacheState (Id, NextPageToken) VALUES (1, 'old-token');
            PRAGMA user_version = 3;
            """, ct);

        var store = db.CreateYoutubeTracksStore();
        var loaded = await store.LoadAsync("google:first-user", ct);

        Assert.Empty(loaded.Tracks);
        Assert.Null(loaded.NextPageToken);
        Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
    }

    [Fact]
    public async Task MigrationFromUnversionedV0ToV4_DropsUnownedLegacyTablesAndUpgrades()
    {
        using var db = new TestSqliteDatabase("legacy-v0.db");
        var ct = TestContext.Current.CancellationToken;

        await db.ExecuteSqlAsync("""
            CREATE TABLE YoutubeTracks (Position INTEGER NOT NULL PRIMARY KEY, Id TEXT NOT NULL, Title TEXT NOT NULL, ChannelTitle TEXT NOT NULL);
            CREATE TABLE YoutubeCacheState (Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1), NextPageToken TEXT NULL);
            INSERT INTO YoutubeTracks (Position, Id, Title, ChannelTitle) VALUES (0, 'unowned-v0', 'Old Track', 'Old Channel');
            PRAGMA user_version = 0;
            """, ct);

        var store = db.CreateYoutubeTracksStore();
        var loaded = await store.LoadAsync("google:first-user", ct);
        Assert.Empty(loaded.Tracks);

        await db.CreateOAuthTokenStore().StoreTokensAsync("google:first-user", "token", null, DateTimeOffset.UtcNow, null, ct);
        await store.SaveAsync(
            "google:first-user",
            TestYoutubeData.Cached("next", TestYoutubeData.Track("fresh", "Fresh", channelTitle: "Artist")),
            ct);

        var reloaded = await store.LoadAsync("google:first-user", ct);
        Assert.Single(reloaded.Tracks);
    }

    [Fact]
    public async Task Load_ReturnsEmptyStateWhenDatabaseIsInvalid()
    {
        using var db = new TestSqliteDatabase("youtube-cache.db");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(db.DatabasePath, "not a sqlite database", ct);
        var store = db.CreateYoutubeTracksStore();

        var loaded = await store.LoadAsync("google:u1", ct);

        Assert.Null(loaded.NextPageToken);
        Assert.Empty(loaded.Tracks);
    }

    [Fact]
    public async Task Load_IgnoresLegacyJsonFileWithoutAttributingToUser()
    {
        using var db = new TestSqliteDatabase("youtube-cache.db");
        var ct = TestContext.Current.CancellationToken;
        db.Directory.WriteText("youtube-tracks.json", """{"NextPageToken":"old","Tracks":[{"Id":"old"}]}""");
        var store = db.CreateYoutubeTracksStore();

        var loaded = await store.LoadAsync("google:u1", ct);

        Assert.Empty(loaded.Tracks);
        Assert.Null(loaded.NextPageToken);
    }
}

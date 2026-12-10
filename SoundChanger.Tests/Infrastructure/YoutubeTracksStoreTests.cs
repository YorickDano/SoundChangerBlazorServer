using Microsoft.Data.Sqlite;
using SoundChanger.Core.Models;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Infrastructure;

public class YoutubeTracksStoreTests
{
    [Fact]
    public async Task SaveAndLoad_RoundTripsTracksAndPagingStatePerUser()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.File("nested"), "youtube-cache.db");
        using var store = new YoutubeTracksStore(path);
        var savedA = new SavedYoutubeTracks
        {
            NextPageToken = "next-a",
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
        var savedB = new SavedYoutubeTracks
        {
            NextPageToken = "next-b",
            Tracks =
            {
                new YoutubeTrack { Id = "b-track", Title = "User B Track", ChannelTitle = "Channel B" }
            }
        };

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
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task ClearAsync_RemovesOnlyTargetUsersTracks()
    {
        using var temp = new TempDirectory();
        using var store = new YoutubeTracksStore(temp.File("youtube-cache.db"));
        var ct = TestContext.Current.CancellationToken;

        await store.SaveAsync("google:user-a", new SavedYoutubeTracks
        {
            NextPageToken = "page-a",
            Tracks = { new YoutubeTrack { Id = "a1", Title = "A1" } }
        }, ct);
        await store.SaveAsync("google:user-b", new SavedYoutubeTracks
        {
            NextPageToken = "page-b",
            Tracks = { new YoutubeTrack { Id = "b1", Title = "B1" } }
        }, ct);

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
        using var temp = new TempDirectory();
        var dbPath = temp.File("legacy-v3.db");
        var ct = TestContext.Current.CancellationToken;

        // Seed a legacy schema v3 database with unowned tracks.
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE YoutubeTracks (Position INTEGER NOT NULL PRIMARY KEY, Id TEXT NOT NULL, Title TEXT NOT NULL, ChannelTitle TEXT NOT NULL);
                CREATE TABLE YoutubeCacheState (Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1), NextPageToken TEXT NULL);
                INSERT INTO YoutubeTracks (Position, Id, Title, ChannelTitle) VALUES (0, 'unowned', 'Old Track', 'Old Channel');
                INSERT INTO YoutubeCacheState (Id, NextPageToken) VALUES (1, 'old-token');
                PRAGMA user_version = 3;
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        using var store = new YoutubeTracksStore(dbPath);
        var loaded = await store.LoadAsync("google:first-user", ct);

        Assert.Empty(loaded.Tracks);
        Assert.Null(loaded.NextPageToken);

        await using var verifyConn = new SqliteConnection($"Data Source={dbPath}");
        await verifyConn.OpenAsync(ct);
        await using var verCmd = verifyConn.CreateCommand();
        verCmd.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt64(await verCmd.ExecuteScalarAsync(ct));
        Assert.Equal(4, version);
    }

    [Fact]
    public async Task MigrationFromUnversionedV0ToV4_DropsUnownedLegacyTablesAndUpgrades()
    {
        using var temp = new TempDirectory();
        var dbPath = temp.File("legacy-v0.db");
        var ct = TestContext.Current.CancellationToken;

        // Simulate an unversioned (user_version = 0) legacy database containing unowned tables.
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE YoutubeTracks (Position INTEGER NOT NULL PRIMARY KEY, Id TEXT NOT NULL, Title TEXT NOT NULL, ChannelTitle TEXT NOT NULL);
                CREATE TABLE YoutubeCacheState (Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1), NextPageToken TEXT NULL);
                INSERT INTO YoutubeTracks (Position, Id, Title, ChannelTitle) VALUES (0, 'unowned-v0', 'Old Track', 'Old Channel');
                PRAGMA user_version = 0;
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        using var store = new YoutubeTracksStore(dbPath);
        var loaded = await store.LoadAsync("google:first-user", ct);
        Assert.Empty(loaded.Tracks);

        // Saving under v4 schema (with UserId column) must succeed after dropping old v0 tables.
        await store.SaveAsync("google:first-user", new SavedYoutubeTracks
        {
            NextPageToken = "next",
            Tracks = { new YoutubeTrack { Id = "fresh", Title = "Fresh", ChannelTitle = "Artist" } }
        }, ct);

        var reloaded = await store.LoadAsync("google:first-user", ct);
        Assert.Single(reloaded.Tracks);
    }

    [Fact]
    public async Task Load_ReturnsEmptyStateWhenDatabaseIsInvalid()
    {
        using var temp = new TempDirectory();
        var path = temp.File("youtube-cache.db");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, "not a sqlite database", ct);
        using var store = new YoutubeTracksStore(path);

        var loaded = await store.LoadAsync("google:u1", ct);

        Assert.Null(loaded.NextPageToken);
        Assert.Empty(loaded.Tracks);
    }

    [Fact]
    public async Task Load_IgnoresLegacyJsonFileWithoutAttributingToUser()
    {
        using var temp = new TempDirectory();
        var legacyPath = temp.File("youtube-tracks.json");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(legacyPath, """{"NextPageToken":"old","Tracks":[{"Id":"old"}]}""", ct);
        using var store = new YoutubeTracksStore(temp.File("youtube-cache.db"));

        var loaded = await store.LoadAsync("google:u1", ct);

        Assert.Empty(loaded.Tracks);
        Assert.Null(loaded.NextPageToken);
    }
}

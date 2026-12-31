using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Infrastructure;

public class SqliteDatabaseTests
{
    [Fact]
    public async Task Migration_V7ToV8_CreatesPresetsTable_KeepsTokensAndCutoffs()
    {
        using var db = new TestSqliteDatabase("legacy-v7.db");
        var dp = new EphemeralDataProtectionProvider();
        var protector = dp.CreateProtector(SqliteOAuthTokenStore.ProtectorPurpose, "google:v7");
        var ct = TestContext.Current.CancellationToken;
        var expiresAt = new DateTimeOffset(2030, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var cutoff = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

        await db.ExecuteSqlAsync($"""
            CREATE TABLE UserOAuthTokens (
                UserId TEXT NOT NULL PRIMARY KEY,
                EncryptedAccessToken TEXT NULL,
                EncryptedRefreshToken TEXT NULL,
                ExpiresAtUtc TEXT NOT NULL,
                Scopes TEXT NULL,
                UpdatedAtUtc TEXT NOT NULL
            );
            CREATE TABLE UserSessionCutoffs (UserId TEXT NOT NULL PRIMARY KEY, NotBeforeUtc TEXT NOT NULL);
            INSERT INTO UserOAuthTokens (UserId, EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc, Scopes, UpdatedAtUtc)
                VALUES ('google:v7', '{protector.Protect("v7-access")}', '{protector.Protect("v7-refresh")}', '{expiresAt:O}', 'yt', '2026-01-01T00:00:00Z');
            INSERT INTO UserSessionCutoffs (UserId, NotBeforeUtc)
                VALUES ('google:v7', '{cutoff:O}');
            PRAGMA user_version = 7;
            """, ct);

        await db.Database.EnsureInitializedAsync(ct);

        Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
        Assert.Equal(3, await db.CountTablesAsync(ct, "UserOAuthTokens", "UserSessionCutoffs", "UserAudioPresets"));

        var tokens = await db.CreateOAuthTokenStore(dp).GetTokensAsync("google:v7", ct);
        Assert.NotNull(tokens);
        Assert.Equal("v7-access", tokens.AccessToken);

        var cutoffs = db.CreateSessionCutoffStore(TestClock.Create(cutoff));
        Assert.True(await cutoffs.IsRevokedAsync("google:v7", cutoff.AddSeconds(-1), ct));

        var saved = await db.CreateAudioPresetStore().SaveAsync("google:v7", "After V8", SoundChanger.Core.Models.AudioEffectsSettings.Default, ct);
        Assert.Equal("After V8", saved.Name);
    }

    [Fact]
    public async Task Migration_V6ToV7_DropsLikesTables_KeepsTokensAndCutoffs()
    {
        using var db = new TestSqliteDatabase("legacy-v6.db");
        var dp = new EphemeralDataProtectionProvider();
        var protector = dp.CreateProtector(SqliteOAuthTokenStore.ProtectorPurpose, "google:v6");
        var ct = TestContext.Current.CancellationToken;
        var expiresAt = new DateTimeOffset(2030, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var cutoff = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

        await db.ExecuteSqlAsync($"""
            CREATE TABLE UserOAuthTokens (
                UserId TEXT NOT NULL PRIMARY KEY,
                EncryptedAccessToken TEXT NULL,
                EncryptedRefreshToken TEXT NULL,
                ExpiresAtUtc TEXT NOT NULL,
                Scopes TEXT NULL,
                UpdatedAtUtc TEXT NOT NULL
            );
            CREATE TABLE YoutubeTracks (
                UserId TEXT NOT NULL, Position INTEGER NOT NULL, Id TEXT NOT NULL, Title TEXT NOT NULL,
                ChannelId TEXT NULL, ChannelTitle TEXT NOT NULL, ThumbnailUrl TEXT NULL, PublishedAt TEXT NULL,
                CategoryId TEXT NULL, DurationTicks INTEGER NULL, ViewCount INTEGER NULL,
                PRIMARY KEY (UserId, Position)
            );
            CREATE INDEX IX_YoutubeTracks_UserId_Id ON YoutubeTracks (UserId, Id);
            CREATE TABLE YoutubeCacheState (UserId TEXT NOT NULL PRIMARY KEY, NextPageToken TEXT NULL, UpdatedAtUtc TEXT NOT NULL);
            CREATE TABLE UserSessionCutoffs (UserId TEXT NOT NULL PRIMARY KEY, NotBeforeUtc TEXT NOT NULL);
            INSERT INTO UserOAuthTokens (UserId, EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc, Scopes, UpdatedAtUtc)
                VALUES ('google:v6', '{protector.Protect("v6-access")}', '{protector.Protect("v6-refresh")}', '{expiresAt:O}', 'yt', '2026-01-01T00:00:00Z');
            INSERT INTO YoutubeTracks (UserId, Position, Id, Title, ChannelTitle)
                VALUES ('google:v6', 0, 'trk1', 'Old Song', 'Artist');
            INSERT INTO YoutubeCacheState (UserId, NextPageToken, UpdatedAtUtc)
                VALUES ('google:v6', 'page-2', '2026-01-01T00:00:00Z');
            INSERT INTO UserSessionCutoffs (UserId, NotBeforeUtc)
                VALUES ('google:v6', '{cutoff:O}');
            PRAGMA user_version = 6;
            """, ct);

        await db.Database.EnsureInitializedAsync(ct);

        Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
        Assert.Equal(0, await db.CountTablesAsync(ct, "YoutubeTracks", "YoutubeCacheState"));

        var tokens = await db.CreateOAuthTokenStore(dp).GetTokensAsync("google:v6", ct);
        Assert.NotNull(tokens);
        Assert.Equal("v6-access", tokens.AccessToken);
        Assert.Equal("v6-refresh", tokens.RefreshToken);
        Assert.Equal(expiresAt, tokens.ExpiresAtUtc);

        var cutoffs = db.CreateSessionCutoffStore(TestClock.Create(cutoff));
        Assert.True(await cutoffs.IsRevokedAsync("google:v6", cutoff.AddSeconds(-1), ct));
        Assert.False(await cutoffs.IsRevokedAsync("google:v6", cutoff.AddSeconds(1), ct));
    }

    [Fact]
    public async Task Migration_V5ToV7_DropsLikesTables_KeepsTokens()
    {
        using var db = new TestSqliteDatabase("legacy-v5.db");
        var dp = new EphemeralDataProtectionProvider();
        var protector = dp.CreateProtector(SqliteOAuthTokenStore.ProtectorPurpose, "google:v5");
        var ct = TestContext.Current.CancellationToken;
        var expiresAt = new DateTimeOffset(2030, 5, 1, 12, 0, 0, TimeSpan.Zero);

        await db.ExecuteSqlAsync($"""
            CREATE TABLE UserOAuthTokens (
                UserId TEXT NOT NULL PRIMARY KEY,
                EncryptedAccessToken TEXT NULL,
                EncryptedRefreshToken TEXT NULL,
                ExpiresAtUtc TEXT NOT NULL,
                Scopes TEXT NULL,
                UpdatedAtUtc TEXT NOT NULL
            );
            CREATE TABLE YoutubeTracks (UserId TEXT NOT NULL, Position INTEGER NOT NULL, Id TEXT NOT NULL, Title TEXT NOT NULL, ChannelTitle TEXT NOT NULL, PRIMARY KEY (UserId, Position));
            CREATE TABLE YoutubeCacheState (UserId TEXT NOT NULL PRIMARY KEY, NextPageToken TEXT NULL, UpdatedAtUtc TEXT NOT NULL);
            INSERT INTO UserOAuthTokens (UserId, EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc, Scopes, UpdatedAtUtc)
                VALUES ('google:v5', '{protector.Protect("v5-access")}', '{protector.Protect("v5-refresh")}', '{expiresAt:O}', 'yt', '2026-01-01T00:00:00Z');
            PRAGMA user_version = 5;
            """, ct);

        await db.Database.EnsureInitializedAsync(ct);

        Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
        Assert.Equal(0, await db.CountTablesAsync(ct, "YoutubeTracks", "YoutubeCacheState"));

        var tokens = await db.CreateOAuthTokenStore(dp).GetTokensAsync("google:v5", ct);
        Assert.NotNull(tokens);
        Assert.Equal("v5-access", tokens.AccessToken);
        Assert.Equal("v5-refresh", tokens.RefreshToken);
    }

    [Fact]
    public async Task Migration_V3ToV7_DropsUnownedRowsAndSetsCurrentVersion()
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

        await db.Database.EnsureInitializedAsync(ct);

        Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
        Assert.Equal(0, await db.CountTablesAsync(ct, "YoutubeTracks", "YoutubeCacheState", "Users"));
        Assert.Equal(3, await db.CountTablesAsync(ct, "UserOAuthTokens", "UserSessionCutoffs", "UserAudioPresets"));
    }

    [Fact]
    public async Task Migration_V0ToV7_DropsUnownedLegacyTablesAndUpgrades()
    {
        using var db = new TestSqliteDatabase("legacy-v0.db");
        var ct = TestContext.Current.CancellationToken;

        await db.ExecuteSqlAsync("""
            CREATE TABLE YoutubeTracks (Position INTEGER NOT NULL PRIMARY KEY, Id TEXT NOT NULL, Title TEXT NOT NULL, ChannelTitle TEXT NOT NULL);
            CREATE TABLE YoutubeCacheState (Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1), NextPageToken TEXT NULL);
            INSERT INTO YoutubeTracks (Position, Id, Title, ChannelTitle) VALUES (0, 'unowned-v0', 'Old Track', 'Old Channel');
            PRAGMA user_version = 0;
            """, ct);

        await db.Database.EnsureInitializedAsync(ct);

        Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
        Assert.Equal(0, await db.CountTablesAsync(ct, "YoutubeTracks", "YoutubeCacheState"));

        var store = db.CreateOAuthTokenStore();
        await store.StoreTokensAsync("google:first-user", "token", null, DateTimeOffset.UtcNow, null, ct);
        Assert.NotNull(await store.GetTokensAsync("google:first-user", ct));
    }

    [Fact]
    public async Task Migration_ConcurrentInitializers_SameFile_Succeed()
    {
        using var db = new TestSqliteDatabase("concurrent-init.db");
        var ct = TestContext.Current.CancellationToken;

        var instances = Enumerable.Range(0, 20)
            .Select(_ => new SqliteDatabase(db.DatabasePath, NullLogger<SqliteDatabase>.Instance))
            .ToList();

        try
        {
            await Task.WhenAll(instances.Select(instance => instance.EnsureInitializedAsync(ct)));
            Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
        }
        finally
        {
            foreach (var instance in instances)
            {
                instance.Dispose();
            }
        }
    }

    [Fact]
    public async Task Migration_NewerVersion_Throws()
    {
        using var db = new TestSqliteDatabase("future.db");
        var ct = TestContext.Current.CancellationToken;

        await db.ExecuteSqlAsync($"PRAGMA user_version = {SqliteDatabase.CurrentSchemaVersion + 1};", ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.Database.EnsureInitializedAsync(ct));
        Assert.Contains("schema version", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Migration_V7WithUserVersion5_PreservesTokensAndCutoffs()
    {
        using var db = new TestSqliteDatabase("rollback-check.db");
        var dp = new EphemeralDataProtectionProvider();
        var ct = TestContext.Current.CancellationToken;
        var expiry = new DateTimeOffset(2030, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var cutoff = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

        var tokenStore = db.CreateOAuthTokenStore(dp);
        await tokenStore.StoreTokensAsync("google:u1", "access-1", "refresh-1", expiry, "yt", ct);
        var clock = TestClock.Create(cutoff);
        await db.CreateSessionCutoffStore(clock).RevokeAllAsync("google:u1", cutoff, ct);

        // Simulate the rollback recipe: lower user_version to 5, then re-open with a fresh initializer.
        await db.ExecuteSqlAsync("PRAGMA user_version = 5;", ct);

        using var reopened = db.Reopen();
        await reopened.EnsureInitializedAsync(ct);

        Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
        var loadedTokens = await new SqliteOAuthTokenStore(
            reopened,
            dp,
            TimeProvider.System,
            NullLogger<SqliteOAuthTokenStore>.Instance).GetTokensAsync("google:u1", ct);
        Assert.NotNull(loadedTokens);
        Assert.Equal("access-1", loadedTokens.AccessToken);
        Assert.Equal("refresh-1", loadedTokens.RefreshToken);
        Assert.True(await db.CreateSessionCutoffStore(clock, reopened).IsRevokedAsync("google:u1", cutoff.AddSeconds(-1), ct));
    }
}

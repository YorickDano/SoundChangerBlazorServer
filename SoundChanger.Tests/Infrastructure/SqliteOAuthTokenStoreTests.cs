using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Persistence)]
public class SqliteOAuthTokenStoreTests
{
    [Fact]
    public async Task SaveReadClear_IsolatesUsersAndPersistsAcrossInstances()
    {
        using var db = new TestSqliteDatabase("tokens.db");
        var dp = new EphemeralDataProtectionProvider();
        var ct = TestContext.Current.CancellationToken;
        var expiryA = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var expiryB = new DateTimeOffset(2030, 1, 2, 12, 0, 0, TimeSpan.Zero);

        using (var cache1 = new MemoryCache(new MemoryCacheOptions()))
        {
            var store1 = db.CreateOAuthTokenStore(dp, cache1);
            await store1.StoreTokensAsync("google:a", "access-a", "refresh-a", expiryA, "yt", ct);
            await store1.StoreTokensAsync("google:b", "access-b", "refresh-b", expiryB, "yt", ct);
        }

        // Open a brand new SqliteDatabase + SqliteOAuthTokenStore pointing at the same file.
        using var cache2 = new MemoryCache(new MemoryCacheOptions());
        var store2 = new SqliteOAuthTokenStore(
            db.Reopen(),
            dp,
            TimeProvider.System,
            NullLogger<SqliteOAuthTokenStore>.Instance,
            cache2);

        var tokensA = await store2.GetTokensAsync("google:a", ct);
        var tokensB = await store2.GetTokensAsync("google:b", ct);

        Assert.NotNull(tokensA);
        Assert.Equal("access-a", tokensA.AccessToken);
        Assert.Equal("refresh-a", tokensA.RefreshToken);
        Assert.Equal(expiryA, tokensA.ExpiresAtUtc);

        Assert.NotNull(tokensB);
        Assert.Equal("access-b", tokensB.AccessToken);
        Assert.Equal("refresh-b", tokensB.RefreshToken);
        Assert.Equal(expiryB, tokensB.ExpiresAtUtc);

        await store2.ClearTokensAsync("google:a", ct);

        var afterClearA = await store2.GetTokensAsync("google:a", ct);
        var afterClearB = await store2.GetTokensAsync("google:b", ct);
        Assert.Null(afterClearA);
        Assert.NotNull(afterClearB);
        Assert.Equal("access-b", afterClearB.AccessToken);
    }

    [Fact]
    public async Task StoreTokensAsync_PreservesExistingRefreshTokenWhenOmittedOnUpdate()
    {
        using var db = new TestSqliteDatabase("tokens.db");
        var store = db.CreateOAuthTokenStore();
        var ct = TestContext.Current.CancellationToken;

        await store.StoreTokensAsync("google:u1", "access-1", "refresh-original", DateTimeOffset.UtcNow.AddHours(1), null, ct);
        await store.StoreTokensAsync("google:u1", "access-2", null, DateTimeOffset.UtcNow.AddHours(2), null, ct);

        var tokens = await store.GetTokensAsync("google:u1", ct);
        Assert.NotNull(tokens);
        Assert.Equal("access-2", tokens.AccessToken);
        Assert.Equal("refresh-original", tokens.RefreshToken);
    }

    [Fact]
    public async Task GetTokensAsync_CorruptedDataProtectionPayload_ClearsOnlyAffectedUser()
    {
        using var db = new TestSqliteDatabase("tokens.db");
        var ct = TestContext.Current.CancellationToken;
        var storeWithOldKey = db.CreateOAuthTokenStore(new EphemeralDataProtectionProvider());
        await storeWithOldKey.StoreTokensAsync("google:old-key-user", "access-old", "refresh-old", DateTimeOffset.UtcNow.AddHours(1), null, ct);

        var storeWithNewKey = db.CreateOAuthTokenStore(new EphemeralDataProtectionProvider());
        await storeWithNewKey.StoreTokensAsync("google:new-key-user", "access-new", "refresh-new", DateTimeOffset.UtcNow.AddHours(1), null, ct);

        var corrupted = await storeWithNewKey.GetTokensAsync("google:old-key-user", ct);
        var healthy = await storeWithNewKey.GetTokensAsync("google:new-key-user", ct);

        Assert.Null(corrupted);
        Assert.NotNull(healthy);
        Assert.Equal("access-new", healthy.AccessToken);
        Assert.Equal("refresh-new", healthy.RefreshToken);
    }

    [Fact]
    public async Task MigrationFromV4ToV5_DropsUsersTableWithoutCascadingDeleteOfOAuthTokens()
    {
        using var db = new TestSqliteDatabase("legacy-v4.db");
        var dp = new EphemeralDataProtectionProvider();
        var protector = dp.CreateProtector(SqliteOAuthTokenStore.ProtectorPurpose);
        var ct = TestContext.Current.CancellationToken;
        var expiresAt = new DateTimeOffset(2030, 5, 1, 12, 0, 0, TimeSpan.Zero);

        var encryptedAccess = protector.Protect("v4-access");
        var encryptedRefresh = protector.Protect("v4-refresh");

        await db.ExecuteSqlAsync($"""
            PRAGMA foreign_keys = ON;
            CREATE TABLE Users (UserId TEXT NOT NULL PRIMARY KEY, Email TEXT NULL, DisplayName TEXT NULL, AvatarUrl TEXT NULL, CreatedAtUtc TEXT NOT NULL, LastSeenAtUtc TEXT NOT NULL);
            CREATE TABLE UserOAuthTokens (
                UserId TEXT NOT NULL PRIMARY KEY,
                EncryptedAccessToken TEXT NULL,
                EncryptedRefreshToken TEXT NULL,
                ExpiresAtUtc TEXT NOT NULL,
                Scopes TEXT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE CASCADE
            );
            CREATE TABLE YoutubeTracks (UserId TEXT NOT NULL, Position INTEGER NOT NULL, Id TEXT NOT NULL, Title TEXT NOT NULL, ChannelId TEXT NULL, ChannelTitle TEXT NOT NULL, ThumbnailUrl TEXT NULL, PublishedAt TEXT NULL, CategoryId TEXT NULL, DurationTicks INTEGER NULL, ViewCount INTEGER NULL, PRIMARY KEY (UserId, Position));
            CREATE TABLE YoutubeCacheState (UserId TEXT NOT NULL PRIMARY KEY, NextPageToken TEXT NULL, UpdatedAtUtc TEXT NOT NULL);
            INSERT INTO Users (UserId, Email, CreatedAtUtc, LastSeenAtUtc) VALUES ('google:v4', 'v4@example.com', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
            INSERT INTO UserOAuthTokens (UserId, EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc, Scopes, UpdatedAtUtc)
                VALUES ('google:v4', '{encryptedAccess}', '{encryptedRefresh}', '{expiresAt:O}', 'yt', '2026-01-01T00:00:00Z');
            PRAGMA user_version = 4;
            """, ct);

        var store = db.CreateOAuthTokenStore(dp);
        var migrated = await store.GetTokensAsync("google:v4", ct);

        Assert.Equal(5, await db.GetUserVersionAsync(ct));
        Assert.NotNull(migrated);
        Assert.Equal("v4-access", migrated.AccessToken);
        Assert.Equal("v4-refresh", migrated.RefreshToken);
        Assert.Equal(expiresAt, migrated.ExpiresAtUtc);

        await using var conn = await db.Database.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Users';";
        var usersTableCount = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        Assert.Equal(0, usersTableCount);
    }
}

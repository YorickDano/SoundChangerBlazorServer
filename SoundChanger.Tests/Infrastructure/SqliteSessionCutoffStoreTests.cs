using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Infrastructure;

public class SqliteSessionCutoffStoreTests
{
    [Fact]
    public async Task FutureCutoff_IgnoredAndReplacedOnLogout_InCacheAndDatabase()
    {
        using var db = new TestSqliteDatabase();
        var ct = TestContext.Current.CancellationToken;
        using var logs = new CapturingLoggerFactory();
        var clock = TestClock.Create();
        var now = clock.GetUtcNow();
        var store = new SqliteSessionCutoffStore(db.Database, clock, logs.CreateLogger<SqliteSessionCutoffStore>());
        await store.RevokeAllAsync("google:a", now.AddHours(1), ct);

        Assert.False(await store.IsRevokedAsync("google:a", now, ct));
        var warning = Assert.Single(logs.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains(LogRedaction.Summarize("google:a"), warning.Message);
        Assert.DoesNotContain("google:a", warning.Message);
        await store.RevokeAllAsync("google:a", now, ct);
        foreach (var reader in new[] { store, db.CreateSessionCutoffStore(clock) })
        {
            Assert.True(await reader.IsRevokedAsync("google:a", now.AddSeconds(-1), ct));
            Assert.False(await reader.IsRevokedAsync("google:a", now, ct));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    public async Task WithinClockSkew_RejectsOlderSessions_EvenAfterEarlierWriteOnColdCache(int seconds)
    {
        using var db = new TestSqliteDatabase();
        var ct = TestContext.Current.CancellationToken;
        var clock = TestClock.Create();
        var now = clock.GetUtcNow();
        var cutoff = now.AddSeconds(seconds);
        await db.CreateSessionCutoffStore(clock).RevokeAllAsync("google:a", cutoff, ct);

        var store = db.CreateSessionCutoffStore(clock);
        await store.RevokeAllAsync("google:a", now, ct);
        Assert.True(await store.IsRevokedAsync("google:a", now, ct));
        Assert.False(await store.IsRevokedAsync("google:a", cutoff, ct));
    }

    [Fact]
    public async Task RevokeAll_WithoutSavedRow_ReportsFailureAndDoesNotAdvanceCache()
    {
        using var db = new TestSqliteDatabase();
        var ct = TestContext.Current.CancellationToken;
        var clock = TestClock.Create();
        var store = db.CreateSessionCutoffStore(clock);
        var now = clock.GetUtcNow();
        Assert.False(await store.IsRevokedAsync("google:a", now.AddSeconds(-1), ct));
        await db.ExecuteSqlAsync("""
            CREATE TRIGGER skip_cutoff BEFORE INSERT ON UserSessionCutoffs
            BEGIN SELECT RAISE(IGNORE); END;
            """, ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RevokeAllAsync("google:a", now, ct));
        Assert.False(await store.IsRevokedAsync("google:a", now.AddSeconds(-1), ct));
    }

    [Fact]
    public async Task RevokeAll_PersistsAcrossReopen()
    {
        using var db = new TestSqliteDatabase("cutoffs.db");
        var ct = TestContext.Current.CancellationToken;
        var cutoff = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

        var clock = TestClock.Create(cutoff);
        var store = db.CreateSessionCutoffStore(clock);
        await store.RevokeAllAsync("google:alice", cutoff, ct);

        var reopened = db.CreateSessionCutoffStore(clock, db.Reopen());
        Assert.True(await reopened.IsRevokedAsync("google:alice", cutoff.AddMilliseconds(-1), ct));
        Assert.False(await reopened.IsRevokedAsync("google:alice", cutoff, ct));
        Assert.False(await reopened.IsRevokedAsync("google:alice", cutoff.AddMilliseconds(1), ct));
    }

    [Fact]
    public async Task RevokeAll_Twice_MovesCutoffForward()
    {
        using var db = new TestSqliteDatabase();
        var ct = TestContext.Current.CancellationToken;
        var first = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var second = first.AddMinutes(5);

        var store = db.CreateSessionCutoffStore(TestClock.Create(second));
        await store.RevokeAllAsync("google:bob", first, ct);
        Assert.False(await store.IsRevokedAsync("google:bob", first.AddMinutes(1), ct));

        await store.RevokeAllAsync("google:bob", second, ct);
        Assert.True(await store.IsRevokedAsync("google:bob", first.AddMinutes(1), ct));
        Assert.False(await store.IsRevokedAsync("google:bob", second.AddSeconds(1), ct));
    }

    [Fact]
    public async Task UnknownUser_NotRevoked()
    {
        using var db = new TestSqliteDatabase();
        var ct = TestContext.Current.CancellationToken;
        var store = db.CreateSessionCutoffStore();

        Assert.False(await store.IsRevokedAsync("google:nobody", DateTimeOffset.UtcNow, ct));
    }

    [Fact]
    public async Task Migrate_FromV5_CreatesCutoffTable_KeepsOAuthTokens()
    {
        using var db = new TestSqliteDatabase("legacy-v5.db");
        var dp = new EphemeralDataProtectionProvider();
        var protector = dp.CreateProtector(SqliteOAuthTokenStore.ProtectorPurpose, "google:v5");
        var ct = TestContext.Current.CancellationToken;
        var expiresAt = new DateTimeOffset(2030, 5, 1, 12, 0, 0, TimeSpan.Zero);

        var encryptedAccess = protector.Protect("v5-access");
        var encryptedRefresh = protector.Protect("v5-refresh");

        await db.ExecuteSqlAsync($"""
            CREATE TABLE UserOAuthTokens (
                UserId TEXT NOT NULL PRIMARY KEY,
                EncryptedAccessToken TEXT NULL,
                EncryptedRefreshToken TEXT NULL,
                ExpiresAtUtc TEXT NOT NULL,
                Scopes TEXT NULL,
                UpdatedAtUtc TEXT NOT NULL
            );
            CREATE TABLE YoutubeTracks (UserId TEXT NOT NULL, Position INTEGER NOT NULL, Id TEXT NOT NULL, Title TEXT NOT NULL, ChannelId TEXT NULL, ChannelTitle TEXT NOT NULL, ThumbnailUrl TEXT NULL, PublishedAt TEXT NULL, CategoryId TEXT NULL, DurationTicks INTEGER NULL, ViewCount INTEGER NULL, PRIMARY KEY (UserId, Position));
            CREATE TABLE YoutubeCacheState (UserId TEXT NOT NULL PRIMARY KEY, NextPageToken TEXT NULL, UpdatedAtUtc TEXT NOT NULL);
            INSERT INTO UserOAuthTokens (UserId, EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc, Scopes, UpdatedAtUtc)
                VALUES ('google:v5', '{encryptedAccess}', '{encryptedRefresh}', '{expiresAt:O}', 'yt', '2026-01-01T00:00:00Z');
            PRAGMA user_version = 5;
            """, ct);

        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var cutoffs = db.CreateSessionCutoffStore(TestClock.Create(now));
        await cutoffs.RevokeAllAsync("google:v5", now, ct);

        Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
        Assert.True(await cutoffs.IsRevokedAsync("google:v5", now.AddSeconds(-1), ct));

        var tokens = await db.CreateOAuthTokenStore(dp).GetTokensAsync("google:v5", ct);
        Assert.NotNull(tokens);
        Assert.Equal("v5-access", tokens.AccessToken);
        Assert.Equal("v5-refresh", tokens.RefreshToken);
        Assert.Equal(expiresAt, tokens.ExpiresAtUtc);
    }
}

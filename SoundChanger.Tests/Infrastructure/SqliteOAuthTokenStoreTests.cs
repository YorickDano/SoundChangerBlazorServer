using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Infrastructure;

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

        var store1 = db.CreateOAuthTokenStore(dp);
        await store1.StoreTokensAsync("google:a", "access-a", "refresh-a", expiryA, "yt", ct);
        await store1.StoreTokensAsync("google:b", "access-b", "refresh-b", expiryB, "yt", ct);

        using var services = new TestServiceContainer().ConfigureServices(collection =>
        {
            collection.AddSingleton(db.Reopen());
            collection.AddSingleton<IDataProtectionProvider>(dp);
            collection.AddSingleton<SqliteOAuthTokenStore>();
        });
        var store2 = services.Get<SqliteOAuthTokenStore>();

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
    public async Task GetTokensAsync_UndecryptableRow_ReturnsNull_AndKeepsRow()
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
        Assert.True(await storeWithNewKey.HasTokensAsync("google:old-key-user", ct));
        Assert.NotNull(await storeWithOldKey.GetTokensAsync("google:old-key-user", ct));
        Assert.NotNull(healthy);
        Assert.Equal("access-new", healthy.AccessToken);
        Assert.Equal("refresh-new", healthy.RefreshToken);
    }

    [Fact]
    public async Task MigrationFromV4ToV7_DropsUsersAndLikesTablesWithoutCascadingDeleteOfOAuthTokens()
    {
        using var db = new TestSqliteDatabase("legacy-v4.db");
        var dp = new EphemeralDataProtectionProvider();
        var protector = dp.CreateProtector(SqliteOAuthTokenStore.ProtectorPurpose, "google:v4");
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

        Assert.Equal(SqliteDatabase.CurrentSchemaVersion, await db.GetUserVersionAsync(ct));
        Assert.NotNull(migrated);
        Assert.Equal("v4-access", migrated.AccessToken);
        Assert.Equal("v4-refresh", migrated.RefreshToken);
        Assert.Equal(expiresAt, migrated.ExpiresAtUtc);

        Assert.Equal(0, await db.CountTablesAsync(ct, "Users", "YoutubeTracks", "YoutubeCacheState"));
    }

    [Theory]
    [InlineData("EncryptedAccessToken")]
    [InlineData("EncryptedRefreshToken")]
    public async Task SwappedEncryptedToken_IsNotDecryptableForOtherUser(string column)
    {
        using var db = new TestSqliteDatabase();
        var store = db.CreateOAuthTokenStore();
        var ct = TestContext.Current.CancellationToken;
        await store.StoreTokensAsync("alice", "token-a", "refresh-a", DateTimeOffset.UtcNow, null, ct);
        await store.StoreTokensAsync("bob", "token-b", "refresh-b", DateTimeOffset.UtcNow, null, ct);
        Assert.NotNull(await store.GetTokensAsync("bob", ct));
        await db.ExecuteSqlAsync($"""
            UPDATE UserOAuthTokens SET {column} =
                (SELECT {column} FROM UserOAuthTokens WHERE UserId = 'alice')
            WHERE UserId = 'bob';
            """, ct);

        Assert.Null(await store.GetTokensAsync("bob", ct));
        Assert.Equal((0, 1), await store.MigrateLegacyProtectionAsync(ct));
        Assert.True(await store.HasTokensAsync("bob", ct));
        Assert.Null(await store.GetTokensAsync("bob", ct));
        Assert.NotNull(await store.GetTokensAsync("alice", ct));
    }

    [Fact]
    public async Task ClearTokens_WhenOnlyRefreshTokenChanged_PreservesTheNewGrant()
    {
        using var db = new TestSqliteDatabase();
        var store = db.CreateOAuthTokenStore();
        var ct = TestContext.Current.CancellationToken;
        var expiry = TestClock.DefaultUtcNow.AddHours(1);
        var original = new StoredOAuthTokens("access", "old", expiry);
        await store.StoreTokensAsync("alice", "access", "old", expiry, cancellationToken: ct);
        await store.StoreTokensAsync("alice", "access", "replacement", expiry, cancellationToken: ct);

        Assert.False(await store.ClearTokensAsync("alice", original, ct));
        var current = original with { RefreshToken = "replacement" };
        Assert.Equal(current, await store.GetTokensAsync("alice", ct));
        Assert.True(await store.ClearTokensAsync("alice", current, ct));
        Assert.False(await store.HasTokensAsync("alice", ct));
    }

    [Fact]
    public async Task TryUpdateRefreshedTokens_AfterClear_ReturnsNull_AndDoesNotInsert()
    {
        using var db = new TestSqliteDatabase();
        var store = db.CreateOAuthTokenStore();
        var ct = TestContext.Current.CancellationToken;
        await store.StoreTokensAsync("alice", "old", "refresh", DateTimeOffset.UtcNow, null, ct);
        Assert.True(await store.HasTokensAsync("alice", ct));
        var expected = Assert.IsType<StoredOAuthTokens>(await store.GetTokensAsync("alice", ct));
        await store.ClearTokensAsync("alice", ct);

        var refreshed = new StoredOAuthTokens("new", null, DateTimeOffset.UtcNow);
        Assert.Null(await store.TryUpdateRefreshedTokensAsync("alice", expected, refreshed, null, ct));
        Assert.False(await store.HasTokensAsync("alice", ct));
    }

    [Fact]
    public async Task TryUpdateRefreshedTokens_KeepsRefreshTokenWhenNull()
    {
        using var db = new TestSqliteDatabase();
        var store = db.CreateOAuthTokenStore();
        var ct = TestContext.Current.CancellationToken;
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        await store.StoreTokensAsync("alice", "old", "refresh", DateTimeOffset.UtcNow, "yt", ct);

        var expected = Assert.IsType<StoredOAuthTokens>(await store.GetTokensAsync("alice", ct));
        var saved = await store.TryUpdateRefreshedTokensAsync("alice", expected, new("new", null, expiry), null, ct);
        Assert.Equal(new StoredOAuthTokens("new", "refresh", expiry), saved);
        Assert.Equal(new StoredOAuthTokens("new", "refresh", expiry), await store.GetTokensAsync("alice", ct));
    }

    [Fact]
    public async Task StartAsync_MigratesLegacyRows_AndIsIdempotent()
    {
        using var db = new TestSqliteDatabase();
        var dp = new EphemeralDataProtectionProvider();
        var store = db.CreateOAuthTokenStore(dp);
        var ct = TestContext.Current.CancellationToken;
        var legacy = dp.CreateProtector(SqliteOAuthTokenStore.LegacyProtectorPurpose);
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        await db.Database.EnsureInitializedAsync(ct);
        await db.ExecuteSqlAsync($"""
            INSERT INTO UserOAuthTokens (UserId, EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc, UpdatedAtUtc)
            VALUES ('alice', '{legacy.Protect("access")}', '{legacy.Protect("refresh")}', '{expiry:O}', '{expiry:O}'),
                   ('bob', NULL, '{legacy.Protect("refresh-b")}', '{expiry:O}', '{expiry:O}'),
                   ('carol', '{legacy.Protect("access-c")}', ' ', '{expiry:O}', '{expiry:O}'),
                   ('dave', '', '{legacy.Protect("refresh-d")}', '{expiry:O}', '{expiry:O}');
            """, ct);
        Assert.Null(await store.GetTokensAsync("alice", ct));

        var otherStore = db.CreateOAuthTokenStore(new EphemeralDataProtectionProvider());
        await otherStore.StoreTokensAsync("lost-key", "old", "refresh", expiry, null, ct);
        var logger = Substitute.For<ILogger<OAuthTokenMaintenanceService>>();
        using var services = new TestServiceContainer().ConfigureServices(collection =>
        {
            collection.AddSingleton(store);
            collection.AddSingleton(logger);
            collection.AddSingleton<OAuthTokenMaintenanceService>();
        });
        var worker = services.Get<OAuthTokenMaintenanceService>();
        await worker.StartAsync(ct);
        await worker.StopAsync(ct);

        var messages = logger.ReceivedCalls().Select(call => call.GetArguments())
            .Where(args => args.Length == 5).ToList();
        Assert.Contains(messages, args => args[0] is LogLevel.Information && args[2]!.ToString()!.Contains("Migrated 4"));
        Assert.Contains(messages, args => args[0] is LogLevel.Error && args[2]!.ToString()!.Contains("1 OAuth token"));
        Assert.NotNull(await otherStore.GetTokensAsync("lost-key", ct));

        Assert.Equal(new StoredOAuthTokens("access", "refresh", expiry), await store.GetTokensAsync("alice", ct));
        Assert.Equal(new StoredOAuthTokens(null, "refresh-b", expiry), await store.GetTokensAsync("bob", ct));
        Assert.Equal(new StoredOAuthTokens("access-c", null, expiry), await store.GetTokensAsync("carol", ct));
        Assert.Equal(new StoredOAuthTokens(null, "refresh-d", expiry), await store.GetTokensAsync("dave", ct));
        Assert.Equal((0, 1), await store.MigrateLegacyProtectionAsync(ct));
    }

    [Fact]
    public async Task MigrateLegacyProtection_LeavesWholeRowIntactWhenOneFieldIsUnreadable()
    {
        using var db = new TestSqliteDatabase();
        var dp = new EphemeralDataProtectionProvider();
        var store = db.CreateOAuthTokenStore(dp);
        var ct = TestContext.Current.CancellationToken;
        var legacy = dp.CreateProtector(SqliteOAuthTokenStore.LegacyProtectorPurpose);
        var oldAccess = legacy.Protect("access");
        await store.StoreTokensAsync("alice", "access", "refresh", DateTimeOffset.UtcNow, null, ct);
        await db.ExecuteSqlAsync($"""
            UPDATE UserOAuthTokens SET EncryptedAccessToken = '{oldAccess}', EncryptedRefreshToken = 'invalid';
            """, ct);

        Assert.Equal((0, 1), await store.MigrateLegacyProtectionAsync(ct));
        await using var connection = await db.Database.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EncryptedAccessToken FROM UserOAuthTokens WHERE UserId = 'alice';";
        Assert.Equal(oldAccess, await command.ExecuteScalarAsync(ct));
    }

    [Fact]
    public async Task PurgeStale_DeletesOnlyRowsOlderThanCutoff()
    {
        using var db = new TestSqliteDatabase();
        var clock = new FakeTimeProvider();
        var store = db.CreateOAuthTokenStore(clock: clock);
        var ct = TestContext.Current.CancellationToken;
        await store.StoreTokensAsync("old", "access", null, clock.GetUtcNow(), null, ct);
        await store.StoreTokensAsync("active", "access", null, clock.GetUtcNow(), null, ct);
        clock.Advance(TimeSpan.FromDays(1));
        await store.StoreTokensAsync("boundary", "access", null, clock.GetUtcNow(), null, ct);
        clock.Advance(TimeSpan.FromDays(180));
        var expected = Assert.IsType<StoredOAuthTokens>(await store.GetTokensAsync("active", ct));
        await store.TryUpdateRefreshedTokensAsync("active", expected, new("new", null, clock.GetUtcNow()), null, ct);

        Assert.Equal(1, await store.PurgeStaleAsync(clock.GetUtcNow().AddDays(-180), ct));
        Assert.False(await store.HasTokensAsync("old", ct));
        Assert.True(await store.HasTokensAsync("boundary", ct));
        Assert.True(await store.HasTokensAsync("active", ct));
    }

    [Fact]
    public async Task MaintenanceWorker_StartupPurgeFailure_IsLoggedAndDoesNotBlockStartup()
    {
        using var db = new TestSqliteDatabase();
        var clock = TestClock.Create();
        var store = db.CreateOAuthTokenStore(clock: clock);
        using var logs = new CapturingLoggerFactory();
        using var worker = new OAuthTokenMaintenanceService(store, clock, logs.CreateLogger<OAuthTokenMaintenanceService>());
        var ct = TestContext.Current.CancellationToken;
        await store.StoreTokensAsync("old", "access", null, clock.GetUtcNow(), null, ct);
        clock.Advance(TimeSpan.FromDays(181));
        await db.ExecuteSqlAsync("""
            CREATE TRIGGER fail_purge BEFORE DELETE ON UserOAuthTokens
            BEGIN SELECT RAISE(FAIL, 'private-db-path'); END;
            """, ct);

        await worker.StartAsync(ct);
        await worker.StopAsync(ct);

        var error = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Null(error.Exception);
        Assert.DoesNotContain("private-db-path", error.Message);
        Assert.True(await store.HasTokensAsync("old", ct));
    }

    [Fact]
    public async Task MaintenanceWorker_PurgesOnlyAfter180DaysOnDailyTick()
    {
        using var db = new TestSqliteDatabase();
        var clock = new ObservableFakeTimeProvider();
        var store = db.CreateOAuthTokenStore(clock: clock);
        using var services = new TestServiceContainer(clock).ConfigureServices(collection =>
        {
            collection.AddSingleton(store);
            collection.AddSingleton<OAuthTokenMaintenanceService>();
        });
        var worker = services.Get<OAuthTokenMaintenanceService>();
        var ct = TestContext.Current.CancellationToken;
        await store.StoreTokensAsync("stale", "access", null, clock.GetUtcNow(), null, ct);
        clock.Advance(TimeSpan.FromDays(1));
        await store.StoreTokensAsync("old", "access", null, clock.GetUtcNow(), null, ct);
        clock.Advance(TimeSpan.FromDays(1));
        await store.StoreTokensAsync("boundary", "access", null, clock.GetUtcNow(), null, ct);
        clock.Advance(TimeSpan.FromDays(179));

        await worker.StartAsync(ct);
        await clock.WaitForTimerRegistrationAsync(ct);
        Assert.False(await store.HasTokensAsync("stale", ct));
        Assert.True(await store.HasTokensAsync("old", ct));
        clock.Advance(TimeSpan.FromDays(1));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (await store.HasTokensAsync("old", timeout.Token))
        {
            await Task.Delay(10, timeout.Token);
        }

        await worker.StopAsync(ct);
        Assert.True(await store.HasTokensAsync("boundary", ct));
    }

    [Fact]
    public void StoredOAuthTokens_ToString_DoesNotContainTokens()
    {
        var tokens = new StoredOAuthTokens("private-access", "private-refresh", DateTimeOffset.UtcNow);
        var text = tokens.ToString();
        Assert.DoesNotContain("private", text);
        Assert.Contains("HasAccessToken = True", text);
        Assert.Contains("HasRefreshToken = True", text);
        Assert.Contains(tokens.ExpiresAtUtc.ToString("O"), text);
    }
}

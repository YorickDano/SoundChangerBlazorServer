using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Infrastructure;

public class SqliteTokenStorageServiceTests
{
    [Fact]
    public async Task StoreReadClear_IsolatesUsersAndPersistsAcrossInstances()
    {
        using var temp = new TempDirectory();
        var dbPath = temp.File("tokens.db");
        var dp = new EphemeralDataProtectionProvider();
        var ct = TestContext.Current.CancellationToken;
        var expiryA = new DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var expiryB = new DateTime(2030, 1, 2, 12, 0, 0, DateTimeKind.Utc);

        using (var db1 = new SqliteDatabase(dbPath))
        using (var cache1 = new MemoryCache(new MemoryCacheOptions()))
        {
            var store1 = new SqliteTokenStorageService(db1, dp, cache1);
            await store1.StoreTokensAsync("google:a", "access-a", "refresh-a", expiryA, "yt", ct);
            await store1.StoreTokensAsync("google:b", "access-b", "refresh-b", expiryB, "yt", ct);
        }

        // Open a brand new SqliteDatabase + SqliteTokenStorageService pointing at the same file.
        using var db2 = new SqliteDatabase(dbPath);
        using var cache2 = new MemoryCache(new MemoryCacheOptions());
        var store2 = new SqliteTokenStorageService(db2, dp, cache2);

        var tokensA = await store2.GetTokensAsync("google:a", ct);
        var tokensB = await store2.GetTokensAsync("google:b", ct);

        Assert.Equal("access-a", tokensA.AccessToken);
        Assert.Equal("refresh-a", tokensA.RefreshToken);
        Assert.Equal(expiryA, tokensA.ExpiresAt);

        Assert.Equal("access-b", tokensB.AccessToken);
        Assert.Equal("refresh-b", tokensB.RefreshToken);
        Assert.Equal(expiryB, tokensB.ExpiresAt);

        await store2.ClearTokensAsync("google:a", ct);

        var afterClearA = await store2.GetTokensAsync("google:a", ct);
        var afterClearB = await store2.GetTokensAsync("google:b", ct);
        Assert.Null(afterClearA.AccessToken);
        Assert.Null(afterClearA.RefreshToken);
        Assert.Equal("access-b", afterClearB.AccessToken);
    }

    [Fact]
    public async Task StoreTokensAsync_PreservesExistingRefreshTokenWhenOmittedOnUpdate()
    {
        using var temp = new TempDirectory();
        using var db = new SqliteDatabase(temp.File("tokens.db"));
        var store = new SqliteTokenStorageService(db, new EphemeralDataProtectionProvider());
        var ct = TestContext.Current.CancellationToken;

        await store.StoreTokensAsync("google:u1", "access-1", "refresh-original", DateTime.UtcNow.AddHours(1), null, ct);
        await store.StoreTokensAsync("google:u1", "access-2", null, DateTime.UtcNow.AddHours(2), null, ct);

        var tokens = await store.GetTokensAsync("google:u1", ct);
        Assert.Equal("access-2", tokens.AccessToken);
        Assert.Equal("refresh-original", tokens.RefreshToken);
    }

    [Fact]
    public async Task GetTokensAsync_CorruptedDataProtectionPayload_ClearsOnlyAffectedUser()
    {
        using var temp = new TempDirectory();
        var dbPath = temp.File("tokens.db");
        var ct = TestContext.Current.CancellationToken;
        var dp1 = new EphemeralDataProtectionProvider();
        var dp2 = new EphemeralDataProtectionProvider();

        using var db = new SqliteDatabase(dbPath);
        var storeWithOldKey = new SqliteTokenStorageService(db, dp1);
        await storeWithOldKey.StoreTokensAsync("google:old-key-user", "access-old", "refresh-old", DateTime.UtcNow.AddHours(1), null, ct);

        var storeWithNewKey = new SqliteTokenStorageService(db, dp2);
        await storeWithNewKey.StoreTokensAsync("google:new-key-user", "access-new", "refresh-new", DateTime.UtcNow.AddHours(1), null, ct);

        var corrupted = await storeWithNewKey.GetTokensAsync("google:old-key-user", ct);
        var healthy = await storeWithNewKey.GetTokensAsync("google:new-key-user", ct);

        Assert.Null(corrupted.AccessToken);
        Assert.Null(corrupted.RefreshToken);
        Assert.Equal("access-new", healthy.AccessToken);
        Assert.Equal("refresh-new", healthy.RefreshToken);
    }
}

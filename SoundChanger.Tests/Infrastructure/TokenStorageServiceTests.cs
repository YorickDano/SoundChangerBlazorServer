using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using SoundChanger.Infrastructure.OAuth;

namespace SoundChanger.Tests.Infrastructure;

public class TokenStorageServiceTests
{
    [Fact]
    public async Task StoreAndGetTokens_RoundTripsValues()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new TokenStorageService(new EphemeralDataProtectionProvider(), cache);
        var expiresAt = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        await service.StoreTokensAsync("access", "refresh", expiresAt);
        var tokens = await service.GetTokensAsync();

        Assert.Equal("access", tokens.AccessToken);
        Assert.Equal("refresh", tokens.RefreshToken);
        Assert.Equal(expiresAt, tokens.ExpiresAt);
    }

    [Fact]
    public async Task StoreTokens_KeepsOldRefreshTokenWhenNewOneIsMissing()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new TokenStorageService(new EphemeralDataProtectionProvider(), cache);

        await service.StoreTokensAsync("access-1", "refresh", DateTime.UtcNow);
        await service.StoreTokensAsync("access-2", null, DateTime.UtcNow.AddHours(1));

        var tokens = await service.GetTokensAsync();

        Assert.Equal("access-2", tokens.AccessToken);
        Assert.Equal("refresh", tokens.RefreshToken);
    }

    [Fact]
    public async Task GetTokens_WhenEmpty_ReturnsDefaults()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new TokenStorageService(new EphemeralDataProtectionProvider(), cache);

        var tokens = await service.GetTokensAsync();

        Assert.Null(tokens.AccessToken);
        Assert.Null(tokens.RefreshToken);
        Assert.Equal(DateTime.MinValue, tokens.ExpiresAt);
    }

    [Fact]
    public async Task ClearTokens_RemovesStoredTokens()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new TokenStorageService(new EphemeralDataProtectionProvider(), cache);

        await service.StoreTokensAsync("access", "refresh", DateTime.UtcNow.AddHours(1));
        await service.ClearTokensAsync();

        var tokens = await service.GetTokensAsync();

        Assert.Null(tokens.AccessToken);
        Assert.Null(tokens.RefreshToken);
        Assert.Equal(DateTime.MinValue, tokens.ExpiresAt);
    }
}

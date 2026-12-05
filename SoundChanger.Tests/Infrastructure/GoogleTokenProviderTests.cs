using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Infrastructure;

public class GoogleTokenProviderTests
{
    [Fact]
    public async Task GetAccessTokenAsync_ReturnsStillValidCachedToken()
    {
        var clock = new FakeTimeProvider();
        var storage = new FakeTokenStorageService
        {
            AccessToken = "cached-access",
            RefreshToken = "refresh",
            ExpiresAt = clock.GetUtcNow().UtcDateTime.AddHours(1)
        };
        var tokenService = new FakeGoogleTokenService();
        var provider = new GoogleTokenProvider(storage, tokenService, clock);

        var token = await provider.GetAccessTokenAsync(TestContext.Current.CancellationToken);

        Assert.Equal("cached-access", token);
        Assert.Equal(0, tokenService.RefreshCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_RefreshesExpiredTokenAndStoresIt()
    {
        var clock = new FakeTimeProvider();
        var storage = new FakeTokenStorageService
        {
            AccessToken = "expired",
            RefreshToken = "refresh",
            ExpiresAt = clock.GetUtcNow().UtcDateTime.AddMinutes(-1)
        };
        var tokenService = new FakeGoogleTokenService();
        var provider = new GoogleTokenProvider(storage, tokenService, clock);

        var token = await provider.GetAccessTokenAsync(TestContext.Current.CancellationToken);

        Assert.Equal("refreshed-access", token);
        Assert.Equal(1, tokenService.RefreshCalls);
        Assert.Equal("refresh", tokenService.LastRefreshToken);
        Assert.Equal("refreshed-access", storage.AccessToken);
        Assert.Equal(1, storage.StoreCalls);
        Assert.True(storage.ExpiresAt > clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task GetAccessTokenAsync_ThrowsWithoutRefreshToken()
    {
        var provider = new GoogleTokenProvider(
            new FakeTokenStorageService(),
            new FakeGoogleTokenService(),
            new FakeTimeProvider());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => provider.GetAccessTokenAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetAccessTokenAsync_KeepsRefreshTokenWhenGoogleOmitsIt()
    {
        var clock = new FakeTimeProvider();
        var storage = new FakeTokenStorageService
        {
            RefreshToken = "refresh",
            ExpiresAt = clock.GetUtcNow().UtcDateTime.AddMinutes(-1)
        };
        var tokenService = new FakeGoogleTokenService
        {
            RefreshResult = new SoundChanger.Core.Models.GoogleTokenResponse
            {
                AccessToken = "new-access",
                ExpiresIn = 3600
            }
        };
        var provider = new GoogleTokenProvider(storage, tokenService, clock);

        await provider.GetAccessTokenAsync(TestContext.Current.CancellationToken);

        Assert.Equal("refresh", storage.RefreshToken);
    }
}

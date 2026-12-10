using SoundChanger.Core.Models;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Infrastructure;

public class GoogleTokenProviderTests
{
    [Fact]
    public async Task GetAccessTokenAsync_ThrowsWhenUserIsGuest()
    {
        using var locks = new UserRefreshLockRegistry();
        var provider = new GoogleTokenProvider(
            FakeUserContext.Guest(),
            new FakeTokenStorageService(),
            new FakeGoogleTokenService(),
            new FakeTimeProvider(),
            locks);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => provider.GetAccessTokenAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetAccessTokenAsync_ReturnsStillValidCachedToken()
    {
        var clock = new FakeTimeProvider();
        var userContext = FakeUserContext.Authenticated("google:u1");
        var storage = new FakeTokenStorageService();
        storage.Seed("google:u1", "cached-access", "refresh", clock.GetUtcNow().UtcDateTime.AddHours(1));

        var tokenService = new FakeGoogleTokenService();
        using var locks = new UserRefreshLockRegistry();
        var provider = new GoogleTokenProvider(userContext, storage, tokenService, clock, locks);

        var token = await provider.GetAccessTokenAsync(TestContext.Current.CancellationToken);

        Assert.Equal("cached-access", token);
        Assert.Equal(0, tokenService.RefreshCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_RefreshesExpiredTokenAndStoresIt()
    {
        var clock = new FakeTimeProvider();
        var userContext = FakeUserContext.Authenticated("google:u1");
        var storage = new FakeTokenStorageService();
        storage.Seed("google:u1", "expired", "refresh", clock.GetUtcNow().UtcDateTime.AddMinutes(-1));

        var tokenService = new FakeGoogleTokenService();
        using var locks = new UserRefreshLockRegistry();
        var provider = new GoogleTokenProvider(userContext, storage, tokenService, clock, locks);

        var token = await provider.GetAccessTokenAsync(TestContext.Current.CancellationToken);
        var stored = await storage.GetTokensAsync("google:u1", TestContext.Current.CancellationToken);

        Assert.Equal("refreshed-access", token);
        Assert.Equal(1, tokenService.RefreshCalls);
        Assert.Equal("refresh", tokenService.LastRefreshToken);
        Assert.Equal("refreshed-access", stored.AccessToken);
        Assert.Equal(1, storage.StoreCalls);
        Assert.True(stored.ExpiresAt > clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task GetAccessTokenAsync_SerializesConcurrentRefreshesForSameUser()
    {
        var clock = new FakeTimeProvider();
        var storage = new FakeTokenStorageService();
        storage.Seed("google:u1", "expired", "refresh-u1", clock.GetUtcNow().UtcDateTime.AddMinutes(-5));

        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tokenService = new FakeGoogleTokenService
        {
            OnRefresh = async (refreshToken, ct) =>
            {
                refreshStarted.TrySetResult();
                await allowFinish.Task.WaitAsync(ct);
                return new GoogleTokenResponse
                {
                    AccessToken = "fresh-u1",
                    RefreshToken = refreshToken,
                    ExpiresIn = 3600
                };
            }
        };

        using var locks = new UserRefreshLockRegistry();
        var providerTab1 = new GoogleTokenProvider(FakeUserContext.Authenticated("google:u1"), storage, tokenService, clock, locks);
        var providerTab2 = new GoogleTokenProvider(FakeUserContext.Authenticated("google:u1"), storage, tokenService, clock, locks);

        var task1 = providerTab1.GetAccessTokenAsync(TestContext.Current.CancellationToken);
        await refreshStarted.Task;
        var task2 = providerTab2.GetAccessTokenAsync(TestContext.Current.CancellationToken);

        allowFinish.SetResult();
        var results = await Task.WhenAll(task1, task2);

        Assert.Equal(["fresh-u1", "fresh-u1"], results);
        Assert.Equal(1, tokenService.RefreshCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_DifferentUsersDoNotBlockEachOther()
    {
        var clock = new FakeTimeProvider();
        var storage = new FakeTokenStorageService();
        storage.Seed("google:user-a", "expired-a", "refresh-a", clock.GetUtcNow().UtcDateTime.AddMinutes(-5));
        storage.Seed("google:user-b", "expired-b", "refresh-b", clock.GetUtcNow().UtcDateTime.AddMinutes(-5));

        var userAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUserAFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tokenService = new FakeGoogleTokenService
        {
            OnRefresh = async (refreshToken, ct) =>
            {
                if (refreshToken == "refresh-a")
                {
                    userAStarted.TrySetResult();
                    await allowUserAFinish.Task.WaitAsync(ct);
                    return new GoogleTokenResponse { AccessToken = "fresh-a", ExpiresIn = 3600 };
                }

                return new GoogleTokenResponse { AccessToken = "fresh-b", ExpiresIn = 3600 };
            }
        };

        using var locks = new UserRefreshLockRegistry();
        var providerA = new GoogleTokenProvider(FakeUserContext.Authenticated("google:user-a"), storage, tokenService, clock, locks);
        var providerB = new GoogleTokenProvider(FakeUserContext.Authenticated("google:user-b"), storage, tokenService, clock, locks);

        var taskA = providerA.GetAccessTokenAsync(TestContext.Current.CancellationToken);
        await userAStarted.Task;

        // User B must finish even while User A is blocked inside RefreshTokenAsync.
        var tokenB = await providerB.GetAccessTokenAsync(TestContext.Current.CancellationToken);
        Assert.Equal("fresh-b", tokenB);
        Assert.False(taskA.IsCompleted);

        allowUserAFinish.SetResult();
        var tokenA = await taskA;
        Assert.Equal("fresh-a", tokenA);
    }

    [Fact]
    public async Task GetAccessTokenAsync_InvalidGrant_ClearsTokensAndThrowsUnauthorized()
    {
        var clock = new FakeTimeProvider();
        var storage = new FakeTokenStorageService();
        storage.Seed("google:u1", "expired", "revoked-refresh", clock.GetUtcNow().UtcDateTime.AddMinutes(-5));

        var tokenService = new FakeGoogleTokenService
        {
            OnRefresh = (_, _) => throw new InvalidOperationException("Google token request failed (400): invalid_grant.")
        };

        using var locks = new UserRefreshLockRegistry();
        var provider = new GoogleTokenProvider(FakeUserContext.Authenticated("google:u1"), storage, tokenService, clock, locks);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => provider.GetAccessTokenAsync(TestContext.Current.CancellationToken));

        var remaining = await storage.GetTokensAsync("google:u1", TestContext.Current.CancellationToken);
        Assert.Null(remaining.AccessToken);
        Assert.Null(remaining.RefreshToken);
        Assert.Equal(1, storage.ClearCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_KeepsRefreshTokenWhenGoogleOmitsIt()
    {
        var clock = new FakeTimeProvider();
        var storage = new FakeTokenStorageService();
        storage.Seed("google:u1", null, "refresh", clock.GetUtcNow().UtcDateTime.AddMinutes(-1));

        var tokenService = new FakeGoogleTokenService
        {
            RefreshResult = new GoogleTokenResponse
            {
                AccessToken = "new-access",
                ExpiresIn = 3600
            }
        };
        using var locks = new UserRefreshLockRegistry();
        var provider = new GoogleTokenProvider(FakeUserContext.Authenticated("google:u1"), storage, tokenService, clock, locks);

        await provider.GetAccessTokenAsync(TestContext.Current.CancellationToken);
        var stored = await storage.GetTokensAsync("google:u1", TestContext.Current.CancellationToken);

        Assert.Equal("refresh", stored.RefreshToken);
    }
}

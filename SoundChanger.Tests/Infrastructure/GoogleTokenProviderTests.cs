using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class GoogleTokenProviderTests
{
    [Fact]
    public async Task GetAccessTokenAsync_ThrowsWhenUserIsGuest()
    {
        using var harness = new OAuthTestHarness();
        var provider = harness.CreateTokenProvider(FakeUserContext.Guest());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => provider.GetAccessTokenAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetAccessTokenAsync_ReturnsStillValidCachedToken()
    {
        using var harness = new OAuthTestHarness();
        harness.TokenStorage.Seed("google:u1", "cached-access", "refresh", harness.Clock.GetUtcNow().UtcDateTime.AddHours(1));
        var provider = harness.CreateTokenProvider(FakeUserContext.Authenticated("google:u1"));

        var token = await provider.GetAccessTokenAsync(TestContext.Current.CancellationToken);

        Assert.Equal("cached-access", token);
        Assert.Equal(0, harness.GoogleTokenService.RefreshCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_RefreshesExpiredTokenAndStoresIt()
    {
        using var harness = new OAuthTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.TokenStorage.Seed("google:u1", "expired", "refresh", harness.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1));
        var provider = harness.CreateTokenProvider(FakeUserContext.Authenticated("google:u1"));

        var token = await provider.GetAccessTokenAsync(ct);
        var stored = await harness.TokenStorage.GetTokensAsync("google:u1", ct);

        Assert.Equal("refreshed-access", token);
        Assert.Equal(1, harness.GoogleTokenService.RefreshCalls);
        Assert.Equal("refresh", harness.GoogleTokenService.LastRefreshToken);
        Assert.Equal("refreshed-access", stored.AccessToken);
        Assert.Equal(1, harness.TokenStorage.StoreCalls);
        Assert.True(stored.ExpiresAt > harness.Clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task GetAccessTokenAsync_SerializesConcurrentRefreshesForSameUser()
    {
        using var harness = new OAuthTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.TokenStorage.Seed("google:u1", "expired", "refresh-u1", harness.Clock.GetUtcNow().UtcDateTime.AddMinutes(-5));

        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.GoogleTokenService.OnRefresh = async (refreshToken, token) =>
        {
            refreshStarted.TrySetResult();
            await allowFinish.Task.WaitAsync(token);
            return new GoogleTokenResponse
            {
                AccessToken = "fresh-u1",
                RefreshToken = refreshToken,
                ExpiresIn = 3600
            };
        };

        var providerTab1 = harness.CreateTokenProvider(FakeUserContext.Authenticated("google:u1"));
        var providerTab2 = harness.CreateTokenProvider(FakeUserContext.Authenticated("google:u1"));

        var task1 = providerTab1.GetAccessTokenAsync(ct);
        await refreshStarted.Task;
        var task2 = providerTab2.GetAccessTokenAsync(ct);

        allowFinish.SetResult();
        var results = await Task.WhenAll(task1, task2);

        Assert.Equal(["fresh-u1", "fresh-u1"], results);
        Assert.Equal(1, harness.GoogleTokenService.RefreshCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_DifferentUsersDoNotBlockEachOther()
    {
        using var harness = new OAuthTestHarness();
        var ct = TestContext.Current.CancellationToken;
        var expiredAt = harness.Clock.GetUtcNow().UtcDateTime.AddMinutes(-5);
        harness.TokenStorage
            .Seed("google:user-a", "expired-a", "refresh-a", expiredAt)
            .Seed("google:user-b", "expired-b", "refresh-b", expiredAt);

        var userAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUserAFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.GoogleTokenService.OnRefresh = async (refreshToken, token) =>
        {
            if (refreshToken == "refresh-a")
            {
                userAStarted.TrySetResult();
                await allowUserAFinish.Task.WaitAsync(token);
                return new GoogleTokenResponse { AccessToken = "fresh-a", ExpiresIn = 3600 };
            }

            return new GoogleTokenResponse { AccessToken = "fresh-b", ExpiresIn = 3600 };
        };

        var providerA = harness.CreateTokenProvider(FakeUserContext.Authenticated("google:user-a"));
        var providerB = harness.CreateTokenProvider(FakeUserContext.Authenticated("google:user-b"));

        var taskA = providerA.GetAccessTokenAsync(ct);
        await userAStarted.Task;

        var tokenB = await providerB.GetAccessTokenAsync(ct);
        Assert.Equal("fresh-b", tokenB);
        Assert.False(taskA.IsCompleted);

        allowUserAFinish.SetResult();
        var tokenA = await taskA;
        Assert.Equal("fresh-a", tokenA);
    }

    [Fact]
    public async Task GetAccessTokenAsync_InvalidGrant_ClearsTokensAndThrowsUnauthorized()
    {
        using var harness = new OAuthTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.TokenStorage.Seed("google:u1", "expired", "revoked-refresh", harness.Clock.GetUtcNow().UtcDateTime.AddMinutes(-5));
        harness.GoogleTokenService.OnRefresh = (_, _) =>
            throw new InvalidOperationException("Google token request failed (400): invalid_grant.");

        var provider = harness.CreateTokenProvider(FakeUserContext.Authenticated("google:u1"));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.GetAccessTokenAsync(ct));

        var remaining = await harness.TokenStorage.GetTokensAsync("google:u1", ct);
        Assert.Null(remaining.AccessToken);
        Assert.Null(remaining.RefreshToken);
        Assert.Equal(1, harness.TokenStorage.ClearCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_KeepsRefreshTokenWhenGoogleOmitsIt()
    {
        using var harness = new OAuthTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.TokenStorage.Seed("google:u1", null, "refresh", harness.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1));
        harness.GoogleTokenService.RefreshResult = new GoogleTokenResponse
        {
            AccessToken = "new-access",
            ExpiresIn = 3600
        };
        var provider = harness.CreateTokenProvider(FakeUserContext.Authenticated("google:u1"));

        await provider.GetAccessTokenAsync(ct);
        var stored = await harness.TokenStorage.GetTokensAsync("google:u1", ct);

        Assert.Equal("refresh", stored.RefreshToken);
    }
}

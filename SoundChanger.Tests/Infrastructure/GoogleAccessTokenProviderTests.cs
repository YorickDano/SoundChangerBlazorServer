using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class GoogleAccessTokenProviderTests
{
    [Fact]
    public async Task GetAccessTokenAsync_ThrowsWhenUserIsGuest()
    {
        using var harness = new OAuthTestHarness();
        var provider = harness.CreateAccessTokenProvider(FakeUserContext.Guest());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => provider.GetAccessTokenAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetAccessTokenAsync_ReturnsStillValidCachedToken()
    {
        using var harness = new OAuthTestHarness();
        harness.OAuthTokenStore.Seed("google:u1", "cached-access", "refresh", harness.Clock.GetUtcNow().AddHours(1));
        var provider = harness.CreateAccessTokenProvider(FakeUserContext.Authenticated("google:u1"));

        var token = await provider.GetAccessTokenAsync(TestContext.Current.CancellationToken);

        Assert.Equal("cached-access", token);
        Assert.Equal(0, harness.GoogleOAuthClient.RefreshCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_RefreshesExpiredTokenAndStoresIt()
    {
        using var harness = new OAuthTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.OAuthTokenStore.Seed("google:u1", "expired", "refresh", harness.Clock.GetUtcNow().AddMinutes(-1));
        var provider = harness.CreateAccessTokenProvider(FakeUserContext.Authenticated("google:u1"));

        var token = await provider.GetAccessTokenAsync(ct);
        var stored = await harness.OAuthTokenStore.GetTokensAsync("google:u1", ct);

        Assert.Equal("refreshed-access", token);
        Assert.Equal(1, harness.GoogleOAuthClient.RefreshCalls);
        Assert.Equal("refresh", harness.GoogleOAuthClient.LastRefreshToken);
        Assert.NotNull(stored);
        Assert.Equal("refreshed-access", stored.AccessToken);
        Assert.Equal(1, harness.OAuthTokenStore.UpdateCalls);
        Assert.Equal(0, harness.OAuthTokenStore.StoreCalls);
        Assert.True(stored.ExpiresAtUtc > harness.Clock.GetUtcNow());
    }

    [Fact]
    public async Task Refresh_WhenRowDeletedConcurrently_ThrowsReauthorization()
    {
        using var harness = new OAuthTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.OAuthTokenStore.Seed("google:u1", "expired", "refresh");
        var provider = harness.CreateAccessTokenProvider(FakeUserContext.Authenticated("google:u1"));
        harness.GoogleOAuthClient.OnRefresh = async (_, token) =>
        {
            await harness.FlowService.DisconnectAsync("google:u1", token);
            return new GoogleTokenResponse { AccessToken = "late", ExpiresInSeconds = 3600 };
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.GetAccessTokenAsync(ct));
        Assert.False(await harness.OAuthTokenStore.HasTokensAsync("google:u1", ct));
    }

    [Fact]
    public async Task GetAccessTokenAsync_SerializesConcurrentRefreshesForSameUser()
    {
        using var harness = new OAuthTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.OAuthTokenStore.Seed("google:u1", "expired", "refresh-u1", harness.Clock.GetUtcNow().AddMinutes(-5));

        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.GoogleOAuthClient.OnRefresh = async (refreshToken, token) =>
        {
            refreshStarted.TrySetResult();
            await allowFinish.Task.WaitAsync(token);
            return new GoogleTokenResponse
            {
                AccessToken = "fresh-u1",
                RefreshToken = refreshToken,
                ExpiresInSeconds = 3600
            };
        };

        var providerTab1 = harness.CreateAccessTokenProvider(FakeUserContext.Authenticated("google:u1"));
        var providerTab2 = harness.CreateAccessTokenProvider(FakeUserContext.Authenticated("google:u1"));

        var task1 = providerTab1.GetAccessTokenAsync(ct);
        await refreshStarted.Task;
        var task2 = providerTab2.GetAccessTokenAsync(ct);

        allowFinish.SetResult();
        var results = await Task.WhenAll(task1, task2);

        Assert.Equal(["fresh-u1", "fresh-u1"], results);
        Assert.Equal(1, harness.GoogleOAuthClient.RefreshCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_DifferentUsersDoNotBlockEachOther()
    {
        using var harness = new OAuthTestHarness();
        var ct = TestContext.Current.CancellationToken;
        var expiredAt = harness.Clock.GetUtcNow().AddMinutes(-5);
        harness.OAuthTokenStore
            .Seed("google:user-a", "expired-a", "refresh-a", expiredAt)
            .Seed("google:user-b", "expired-b", "refresh-b", expiredAt);

        var userAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUserAFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.GoogleOAuthClient.OnRefresh = async (refreshToken, token) =>
        {
            if (refreshToken == "refresh-a")
            {
                userAStarted.TrySetResult();
                await allowUserAFinish.Task.WaitAsync(token);
                return new GoogleTokenResponse { AccessToken = "fresh-a", ExpiresInSeconds = 3600 };
            }

            return new GoogleTokenResponse { AccessToken = "fresh-b", ExpiresInSeconds = 3600 };
        };

        var providerA = harness.CreateAccessTokenProvider(FakeUserContext.Authenticated("google:user-a"));
        var providerB = harness.CreateAccessTokenProvider(FakeUserContext.Authenticated("google:user-b"));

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
        harness.OAuthTokenStore.Seed("google:u1", "expired", "revoked-refresh", harness.Clock.GetUtcNow().AddMinutes(-5));
        harness.GoogleOAuthClient.OnRefresh = (_, _) =>
            throw new GoogleOAuthException("Google token request failed (400): invalid_grant.", oauthError: "invalid_grant");

        var provider = harness.CreateAccessTokenProvider(FakeUserContext.Authenticated("google:u1"));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provider.GetAccessTokenAsync(ct));

        var remaining = await harness.OAuthTokenStore.GetTokensAsync("google:u1", ct);
        Assert.Null(remaining);
        Assert.Equal(1, harness.OAuthTokenStore.ClearCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_KeepsRefreshTokenWhenGoogleOmitsIt()
    {
        using var harness = new OAuthTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.OAuthTokenStore.Seed("google:u1", null, "refresh", harness.Clock.GetUtcNow().AddMinutes(-1));
        harness.GoogleOAuthClient.RefreshResult = new GoogleTokenResponse
        {
            AccessToken = "new-access",
            ExpiresInSeconds = 3600
        };
        var provider = harness.CreateAccessTokenProvider(FakeUserContext.Authenticated("google:u1"));

        await provider.GetAccessTokenAsync(ct);
        var stored = await harness.OAuthTokenStore.GetTokensAsync("google:u1", ct);

        Assert.NotNull(stored);
        Assert.Equal("refresh", stored.RefreshToken);
    }
}

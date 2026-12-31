using System.Net;
using Google.Apis.Auth.OAuth2.Flows;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChanger.Tests.Testing.Http;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChanger.Tests.Infrastructure;

public class GoogleAccessTokenProviderTests
{
    [Fact]
    public async Task NoTokens_ThrowsReauthorizationRequired()
    {
        using var flow = StubGoogleAuthFlowFactory.Create(_ => throw new InvalidOperationException("Should not call HTTP"));
        using var host = new TestServiceContainer().Replace<IAuthorizationCodeFlow>(flow);
        var provider = host.Get<GoogleAccessTokenProvider>();

        var ex = await Assert.ThrowsAsync<YoutubeReauthorizationRequiredException>(
            () => provider.GetAccessTokenAsync("google:u1", TestContext.Current.CancellationToken));

        Assert.Equal(YoutubeReauthorizationRequiredException.ReasonNoTokens, ex.Reason);
    }

    [Fact]
    public async Task GetAccessTokenAsync_ReturnsStillValidCachedToken()
    {
        var ct = TestContext.Current.CancellationToken;
        var refreshCalls = 0;
        using var flow = StubGoogleAuthFlowFactory.Create(_ =>
        {
            Interlocked.Increment(ref refreshCalls);
            return HttpTestResponses.Json("""{"access_token":"unexpected","expires_in":3600}""");
        });
        using var host = new TestServiceContainer().Replace<IAuthorizationCodeFlow>(flow);
        await host.SeedOAuthTokensAsync("google:u1", "cached-access", "refresh", host.Clock.GetUtcNow().AddHours(1), cancellationToken: ct);
        var provider = host.Get<GoogleAccessTokenProvider>();

        var token = await provider.GetAccessTokenAsync("google:u1", ct);

        Assert.Equal("cached-access", token);
        Assert.Equal(0, refreshCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_RefreshesExpiredTokenAndStoresIt()
    {
        var ct = TestContext.Current.CancellationToken;
        string? capturedBody = null;
        var refreshCalls = 0;
        using var flow = StubGoogleAuthFlowFactory.Create(async (req, token) =>
        {
            Interlocked.Increment(ref refreshCalls);
            capturedBody = await req.Content!.ReadAsStringAsync(token);
            return HttpTestResponses.Json("""
            {
              "access_token": "refreshed-access",
              "expires_in": 3600,
              "scope": "https://www.googleapis.com/auth/youtube.readonly"
            }
            """);
        });
        using var host = new TestServiceContainer().Replace<IAuthorizationCodeFlow>(flow);
        await host.SeedOAuthTokensAsync("google:u1", "expired", "refresh-1", host.Clock.GetUtcNow().AddMinutes(-1), cancellationToken: ct);
        var provider = host.Get<GoogleAccessTokenProvider>();
        var tokenStore = host.Get<IOAuthTokenStore>();

        var token = await provider.GetAccessTokenAsync("google:u1", ct);
        var stored = await tokenStore.GetTokensAsync("google:u1", ct);

        Assert.Equal("refreshed-access", token);
        Assert.Equal(1, refreshCalls);
        Assert.Contains("refresh_token=refresh-1", capturedBody, StringComparison.Ordinal);
        Assert.NotNull(stored);
        Assert.Equal("refreshed-access", stored.AccessToken);
        Assert.Equal("refresh-1", stored.RefreshToken);
        Assert.True(stored.ExpiresAtUtc > host.Clock.GetUtcNow());
    }

    [Fact]
    public async Task Refresh_WhenRowDeletedConcurrently_ThrowsReauthorization()
    {
        var ct = TestContext.Current.CancellationToken;
        YoutubeConnectionService? connectionService = null;
        using var flow = StubGoogleAuthFlowFactory.Create(async (_, token) =>
        {
            await connectionService!.DisconnectAsync("google:u1", token);
            return HttpTestResponses.Json("""{"access_token":"late","expires_in":3600}""");
        });
        using var host = new TestServiceContainer().Replace<IAuthorizationCodeFlow>(flow);
        await host.SeedOAuthTokensAsync("google:u1", "expired", "refresh", host.Clock.GetUtcNow().AddMinutes(-1), cancellationToken: ct);
        connectionService = host.Get<YoutubeConnectionService>();
        var provider = host.Get<GoogleAccessTokenProvider>();

        var ex = await Assert.ThrowsAsync<YoutubeReauthorizationRequiredException>(
            () => provider.GetAccessTokenAsync("google:u1", ct));
        Assert.Equal(YoutubeReauthorizationRequiredException.ReasonNoTokens, ex.Reason);
        Assert.False(await host.Get<IOAuthTokenStore>().HasTokensAsync("google:u1", ct));
    }

    [Fact]
    public async Task ConcurrentRefresh_SameUser_SingleHttpCall()
    {
        var ct = TestContext.Current.CancellationToken;
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCalls = 0;

        using var flow = StubGoogleAuthFlowFactory.Create(async (_, token) =>
        {
            var call = Interlocked.Increment(ref refreshCalls);
            if (call == 1)
            {
                refreshStarted.TrySetResult();
                await allowFinish.Task.WaitAsync(token);
                return HttpTestResponses.Json("""{"access_token":"fresh-1","expires_in":3600}""");
            }

            return HttpTestResponses.Json("""{"access_token":"fresh-2","expires_in":3600}""");
        });

        using var host = new TestServiceContainer().Replace<IAuthorizationCodeFlow>(flow);
        await host.SeedOAuthTokensAsync("google:u1", "expired", "refresh-u1", host.Clock.GetUtcNow().AddMinutes(-5), cancellationToken: ct);
        var provider = host.Get<GoogleAccessTokenProvider>();

        var first = provider.GetAccessTokenAsync("google:u1", ct);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var tasks = Enumerable.Range(0, 4)
            .Select(_ => provider.GetAccessTokenAsync("google:u1", ct))
            .Prepend(first)
            .ToArray();

        allowFinish.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, token => Assert.Equal("fresh-1", token));
        Assert.Equal(1, refreshCalls);

        // Once completed, the single-flight entry is removed so a future expiry refreshes again.
        host.Clock.Advance(TimeSpan.FromHours(2));
        var secondToken = await provider.GetAccessTokenAsync("google:u1", ct);
        Assert.Equal("fresh-2", secondToken);
        Assert.Equal(2, refreshCalls);
    }

    [Fact]
    public async Task GetAccessTokenAsync_DifferentUsersDoNotBlockEachOther()
    {
        var ct = TestContext.Current.CancellationToken;
        var userAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUserAFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var flow = StubGoogleAuthFlowFactory.Create(async (req, token) =>
        {
            var body = await req.Content!.ReadAsStringAsync(token);
            if (body.Contains("refresh-a", StringComparison.Ordinal))
            {
                userAStarted.TrySetResult();
                await allowUserAFinish.Task.WaitAsync(token);
                return HttpTestResponses.Json("""{"access_token":"fresh-a","expires_in":3600}""");
            }

            return HttpTestResponses.Json("""{"access_token":"fresh-b","expires_in":3600}""");
        });

        using var host = new TestServiceContainer().Replace<IAuthorizationCodeFlow>(flow);
        var expiredAt = host.Clock.GetUtcNow().AddMinutes(-5);
        await host.SeedOAuthTokensAsync("google:user-a", "expired-a", "refresh-a", expiredAt, cancellationToken: ct);
        await host.SeedOAuthTokensAsync("google:user-b", "expired-b", "refresh-b", expiredAt, cancellationToken: ct);
        var provider = host.Get<GoogleAccessTokenProvider>();

        var taskA = provider.GetAccessTokenAsync("google:user-a", ct);
        await userAStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var tokenB = await provider.GetAccessTokenAsync("google:user-b", ct);
        Assert.Equal("fresh-b", tokenB);
        Assert.False(taskA.IsCompleted);

        allowUserAFinish.SetResult();
        var tokenA = await taskA;
        Assert.Equal("fresh-a", tokenA);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateRefresh_AfterReconnect_PreservesReplacementTokens(bool invalidGrant)
    {
        var ct = TestContext.Current.CancellationToken;
        IOAuthTokenStore? store = null;
        using var flow = StubGoogleAuthFlowFactory.Create(async (_, token) =>
        {
            await store!.StoreTokensAsync("google:u1", "new", "replacement", DateTimeOffset.UtcNow, cancellationToken: token);
            return invalidGrant
                ? HttpTestResponses.Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest)
                : HttpTestResponses.Json("""{"access_token":"late","refresh_token":"rotated","expires_in":3600}""");
        });
        using var host = new TestServiceContainer().Replace<IAuthorizationCodeFlow>(flow);
        await host.SeedOAuthTokensAsync("google:u1", "expired", "old", host.Clock.GetUtcNow(), cancellationToken: ct);
        store = host.Get<IOAuthTokenStore>();

        await Assert.ThrowsAsync<YoutubeReauthorizationRequiredException>(
            () => host.Get<GoogleAccessTokenProvider>().GetAccessTokenAsync("google:u1", ct));

        var current = await store.GetTokensAsync("google:u1", ct);
        Assert.Equal("replacement", current?.RefreshToken);
        Assert.Equal("new", current?.AccessToken);
    }

    [Fact]
    public async Task InvalidGrant_ClearsTokensAndThrowsReauthorizationRequired()
    {
        var ct = TestContext.Current.CancellationToken;
        using var flow = StubGoogleAuthFlowFactory.Create(_ =>
            HttpTestResponses.Json(
                """{"error":"invalid_grant","error_description":"Token has been expired or revoked."}""",
                HttpStatusCode.BadRequest));

        using var host = new TestServiceContainer().Replace<IAuthorizationCodeFlow>(flow);
        await host.SeedOAuthTokensAsync("google:u1", "expired", "revoked-refresh", host.Clock.GetUtcNow().AddMinutes(-5), cancellationToken: ct);
        var provider = host.Get<GoogleAccessTokenProvider>();
        var tokenStore = host.Get<IOAuthTokenStore>();

        var ex = await Assert.ThrowsAsync<YoutubeReauthorizationRequiredException>(
            () => provider.GetAccessTokenAsync("google:u1", ct));

        Assert.Equal(YoutubeReauthorizationRequiredException.ReasonInvalidGrant, ex.Reason);
        Assert.Null(await tokenStore.GetTokensAsync("google:u1", ct));
        Assert.False(await tokenStore.HasTokensAsync("google:u1", ct));
    }

    [Fact]
    public async Task GetAccessTokenAsync_KeepsRefreshTokenWhenGoogleOmitsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        using var flow = StubGoogleAuthFlowFactory.Create(_ =>
            HttpTestResponses.Json("""{"access_token":"new-access","expires_in":3600}"""));

        using var host = new TestServiceContainer().Replace<IAuthorizationCodeFlow>(flow);
        await host.SeedOAuthTokensAsync("google:u1", "expired-access", "refresh", host.Clock.GetUtcNow().AddMinutes(-1), cancellationToken: ct);
        var provider = host.Get<GoogleAccessTokenProvider>();

        await provider.GetAccessTokenAsync("google:u1", ct);
        var stored = await host.Get<IOAuthTokenStore>().GetTokensAsync("google:u1", ct);

        Assert.NotNull(stored);
        Assert.Equal("new-access", stored.AccessToken);
        Assert.Equal("refresh", stored.RefreshToken);
    }
}

using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class YoutubeOAuthFlowServiceTests
{
    [Fact]
    public async Task CreateAndHandleCallback_ExchangesWithPkceVerifierAndStoresUnderCurrentUser()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var harness = new OAuthTestHarness(clock, useSqliteStores: true);
        var service = harness.FlowService;
        var ct = TestContext.Current.CancellationToken;

        var challenge = await service.CreateConnectChallengeAsync("google:alice", "alice@example.com", ct);
        var query = QueryHelpers.ParseQuery(new Uri(challenge.AuthorizationUrl).Query);
        var state = query["state"].ToString();
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("alice@example.com", query["login_hint"]);
        Assert.Equal("consent", query["prompt"]);

        var redirect = await service.HandleCallbackAsync(
            new YoutubeOAuthCallbackRequest(
                CurrentUserId: "google:alice",
                ProtectedCookie: challenge.ProtectedTicket,
                Code: "auth-code-123",
                State: state,
                Error: null),
            cancellationToken: ct);

        Assert.Equal("/youtubemusic?auth=ok", redirect);
        Assert.Equal(1, harness.GoogleOAuthClient.ExchangeCalls);
        Assert.Equal("auth-code-123", harness.GoogleOAuthClient.LastCode);
        Assert.False(string.IsNullOrWhiteSpace(harness.GoogleOAuthClient.LastCodeVerifier));

        var stored = await harness.ActiveTokenStore.GetTokensAsync("google:alice", ct);
        Assert.NotNull(stored);
        Assert.Equal("exchange-auth-code-123", stored.AccessToken);
        Assert.Equal("refresh-auth-code-123", stored.RefreshToken);
    }

    [Fact]
    public async Task Reconnect_AfterKeyReset_AccessOnlyResponseReplacesUnreadableRefreshToken()
    {
        const string userId = "google:alice";
        using var harness = new OAuthTestHarness(useSqliteStores: true);
        var ct = TestContext.Current.CancellationToken;
        var oldStore = harness.Database!.CreateOAuthTokenStore();
        await oldStore.StoreTokensAsync(userId, "old-access", "old-refresh", harness.Clock.GetUtcNow(), null, ct);

        harness.GoogleOAuthClient.ExchangeResult = new GoogleTokenResponse
        {
            AccessToken = "fresh-access",
            ExpiresInSeconds = 3600
        };

        var challenge = await harness.FlowService.CreateConnectChallengeAsync(userId, null, ct);
        var query = QueryHelpers.ParseQuery(new Uri(challenge.AuthorizationUrl).Query);
        Assert.Equal("consent", query["prompt"]);
        var redirect = await harness.FlowService.HandleCallbackAsync(
            new YoutubeOAuthCallbackRequest(userId, challenge.ProtectedTicket, "code", query["state"], null), ct);

        Assert.Equal("/youtubemusic?auth=ok", redirect);
        var saved = await harness.ActiveTokenStore.GetTokensAsync(userId, ct);
        Assert.NotNull(saved);
        Assert.Equal("fresh-access", saved.AccessToken);
        Assert.Null(saved.RefreshToken);
        var provider = harness.CreateAccessTokenProvider(FakeUserContext.Authenticated(userId));
        Assert.Equal("fresh-access", await provider.GetAccessTokenAsync(ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_DelayedLikesCannotRestoreTracksOrCursor(bool loadMore)
    {
        const string userId = "google:alice";
        var ct = TestContext.Current.CancellationToken;
        using var harness = new OAuthTestHarness(useSqliteStores: true)
            .WithUser(FakeUserContext.Authenticated(userId));
        var tokens = harness.ActiveTokenStore;
        await tokens.StoreTokensAsync(userId, "access", "refresh", harness.Clock.GetUtcNow().AddHours(1), null, ct);
        var vm = harness.GetRequiredService<YoutubeMusicViewModel>();
        if (loadMore)
        {
            harness.YoutubeMusicService.LikedPages[""] = ([TestYoutubeData.Track("first")], "page-2");
            await vm.InitializeAsync();
            Assert.Single((await harness.ActiveTracksStore.LoadAsync(userId, ct)).Tracks);
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.YoutubeMusicService.OnGetLikedTracks = async (_, _, token) =>
        {
            started.SetResult();
            await response.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return ([TestYoutubeData.Track("late")], "stale-cursor");
        };
        var loading = loadMore ? vm.LoadMoreLikedAsync() : vm.InitializeAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Complete the other tab's request after local cleanup but before Google responds to revocation.
        harness.GoogleOAuthClient.OnRevoke = (_, _) =>
        {
            response.SetResult();
            return loading;
        };
        await harness.FlowService.DisconnectAsync(userId, ct);
        await loading.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var saved = await harness.ActiveTracksStore.LoadAsync(userId, ct);
        Assert.Empty(saved.Tracks);
        Assert.Null(saved.NextPageToken);
        Assert.True(vm.NeedsYoutubeConnection);
        Assert.Empty(vm.Shelves);
        Assert.Null(vm.HeroTrack);
        Assert.False(await tokens.HasTokensAsync(userId, ct));
    }

    [Fact]
    public async Task HandleCallback_RejectsMissingCookieStateMismatchAndCrossUserSwap()
    {
        using var harness = new OAuthTestHarness(useSqliteStores: true);
        var service = harness.FlowService;
        var ct = TestContext.Current.CancellationToken;

        var challenge = await service.CreateConnectChallengeAsync("google:alice", "alice@example.com", ct);
        var state = QueryHelpers.ParseQuery(new Uri(challenge.AuthorizationUrl).Query)["state"].ToString();

        var missingCookie = await service.HandleCallbackAsync(
            new YoutubeOAuthCallbackRequest("google:alice", null, "code", state, null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", missingCookie);

        var stateMismatch = await service.HandleCallbackAsync(
            new YoutubeOAuthCallbackRequest("google:alice", challenge.ProtectedTicket, "code", "wrong-state", null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", stateMismatch);

        var crossUser = await service.HandleCallbackAsync(
            new YoutubeOAuthCallbackRequest("google:bob", challenge.ProtectedTicket, "code", state, null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", crossUser);

        var unauth = await service.HandleCallbackAsync(
            new YoutubeOAuthCallbackRequest(null, challenge.ProtectedTicket, "code", state, null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=signin", unauth);

        Assert.Equal(0, harness.GoogleOAuthClient.ExchangeCalls);
    }

    [Fact]
    public async Task DisconnectAsync_ClearsLocalTokensEvenWhenRevokeIsCancelled()
    {
        using var harness = new OAuthTestHarness(useSqliteStores: true);
        var ct = TestContext.Current.CancellationToken;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await harness.ActiveTokenStore.StoreTokensAsync("alice", "access", "refresh", harness.Clock.GetUtcNow(), null, ct);
        await harness.ActiveTracksStore.SaveAsync("alice",
            TestYoutubeData.Cached(tracks: TestYoutubeData.Track("a1", "Alice Song")), ct);
        harness.GoogleOAuthClient.OnRevoke = (_, token) =>
        {
            request.Cancel();
            return Task.FromCanceled(token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.FlowService.DisconnectAsync("alice", request.Token));
        Assert.False(await harness.ActiveTokenStore.HasTokensAsync("alice", ct));
        Assert.Empty((await harness.ActiveTracksStore.LoadAsync("alice", ct)).Tracks);
    }

    [Fact]
    public async Task DisconnectAsync_RevokesAndClearsOnlyCallerTokensAndTracks_EvenIfRevokeFails()
    {
        using var harness = new OAuthTestHarness(useSqliteStores: true);
        var ct = TestContext.Current.CancellationToken;
        harness.GoogleOAuthClient.OnRevoke = (_, _) => throw new HttpRequestException("Upstream Google 500");
        var expiry = harness.Clock.GetUtcNow().AddHours(1);
        await harness.ActiveTokenStore.StoreTokensAsync("google:alice", "access-a", "refresh-a", expiry, null, ct);
        await harness.ActiveTokenStore.StoreTokensAsync("google:bob", "access-b", "refresh-b", expiry, null, ct);

        await harness.ActiveTracksStore.SaveAsync(
            "google:alice",
            TestYoutubeData.Cached(tracks: TestYoutubeData.Track("a1", "Alice Song")),
            ct);
        await harness.ActiveTracksStore.SaveAsync(
            "google:bob",
            TestYoutubeData.Cached(tracks: TestYoutubeData.Track("b1", "Bob Song")),
            ct);

        await harness.FlowService.DisconnectAsync("google:alice", ct);

        Assert.Equal(1, harness.GoogleOAuthClient.RevokeCalls);
        Assert.Equal("refresh-a", harness.GoogleOAuthClient.LastRevokedToken);

        var aliceTokens = await harness.ActiveTokenStore.GetTokensAsync("google:alice", ct);
        var bobTokens = await harness.ActiveTokenStore.GetTokensAsync("google:bob", ct);
        Assert.Null(aliceTokens);
        Assert.NotNull(bobTokens);
        Assert.Equal("access-b", bobTokens.AccessToken);

        var aliceTracks = await harness.ActiveTracksStore.LoadAsync("google:alice", ct);
        var bobTracks = await harness.ActiveTracksStore.LoadAsync("google:bob", ct);
        Assert.Empty(aliceTracks.Tracks);
        Assert.Single(bobTracks.Tracks);
    }

    [Fact]
    public async Task CreateAndHandleCallback_UsesRequestDerivedRedirectUriWhenConfiguredRedirectUriIsEmpty()
    {
        using var harness = new OAuthTestHarness(useSqliteStores: true);
        harness.Replace(Options.Create(TestOptions.GoogleOAuth(o => o.RedirectUri = string.Empty)));
        var service = harness.FlowService;
        var ct = TestContext.Current.CancellationToken;

        const string proxyRedirectUri = "https://music.example.com/oauthcallback";
        var challenge = await service.CreateConnectChallengeAsync(
            "google:alice",
            "alice@example.com",
            proxyRedirectUri,
            ct);
        var query = QueryHelpers.ParseQuery(new Uri(challenge.AuthorizationUrl).Query);
        Assert.Equal(proxyRedirectUri, query["redirect_uri"]);

        var redirect = await service.HandleCallbackAsync(
            new YoutubeOAuthCallbackRequest(
                CurrentUserId: "google:alice",
                ProtectedCookie: challenge.ProtectedTicket,
                Code: "proxy-code",
                State: query["state"].ToString(),
                Error: null,
                RedirectUri: proxyRedirectUri),
            ct);

        Assert.Equal("/youtubemusic?auth=ok", redirect);
        Assert.Equal(proxyRedirectUri, harness.GoogleOAuthClient.LastRedirectUri);
    }
}

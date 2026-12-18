using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class YoutubeOAuthFlowServiceTests
{
    [Fact]
    public async Task CreateAndHandleCallback_ExchangesWithPkceVerifierAndStoresUnderCurrentUser()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var harness = new OAuthTestHarness(clock, useSqliteTracksStore: true);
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

        var stored = await harness.OAuthTokenStore.GetTokensAsync("google:alice", ct);
        Assert.NotNull(stored);
        Assert.Equal("exchange-auth-code-123", stored.AccessToken);
        Assert.Equal("refresh-auth-code-123", stored.RefreshToken);
    }

    [Fact]
    public async Task HandleCallback_RejectsMissingCookieStateMismatchAndCrossUserSwap()
    {
        using var harness = new OAuthTestHarness(useSqliteTracksStore: true);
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
    public async Task DisconnectAsync_RevokesAndClearsOnlyCallerTokensAndTracks_EvenIfRevokeFails()
    {
        using var harness = new OAuthTestHarness(useSqliteTracksStore: true);
        var ct = TestContext.Current.CancellationToken;
        harness.GoogleOAuthClient.OnRevoke = (_, _) => throw new HttpRequestException("Upstream Google 500");
        harness.OAuthTokenStore
            .Seed("google:alice", "access-a", "refresh-a", DateTimeOffset.UtcNow.AddHours(1))
            .Seed("google:bob", "access-b", "refresh-b", DateTimeOffset.UtcNow.AddHours(1));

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

        var aliceTokens = await harness.OAuthTokenStore.GetTokensAsync("google:alice", ct);
        var bobTokens = await harness.OAuthTokenStore.GetTokensAsync("google:bob", ct);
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
        using var harness = new OAuthTestHarness(useSqliteTracksStore: true);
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

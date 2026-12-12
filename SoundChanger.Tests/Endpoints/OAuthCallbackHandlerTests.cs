using Microsoft.AspNetCore.WebUtilities;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Endpoints;

namespace SoundChanger.Tests.Endpoints;

[TestCategory(TestCategory.Unit)]
public class OAuthCallbackHandlerTests
{
    [Fact]
    public async Task CreateAndHandleCallback_ExchangesWithPkceVerifierAndStoresUnderCurrentUser()
    {
        var clock = TestOptions.Clock(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var harness = new OAuthTestHarness(clock, useSqliteTracksStore: true);
        var handler = harness.CallbackHandler;
        var ct = TestContext.Current.CancellationToken;

        var challenge = await handler.CreateConnectChallengeAsync("google:alice", "alice@example.com", ct);
        var query = QueryHelpers.ParseQuery(new Uri(challenge.AuthorizationUrl).Query);
        var state = query["state"].ToString();
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("alice@example.com", query["login_hint"]);
        Assert.Equal("consent", query["prompt"]);

        var redirect = await handler.HandleCallbackAsync(
            new OAuthCallbackRequest(
                CurrentUserId: "google:alice",
                ProtectedCookie: challenge.ProtectedTicket,
                Code: "auth-code-123",
                State: state,
                Error: null),
            cancellationToken: ct);

        Assert.Equal("/youtubemusic?auth=ok", redirect);
        Assert.Equal(1, harness.GoogleTokenService.ExchangeCalls);
        Assert.Equal("auth-code-123", harness.GoogleTokenService.LastCode);
        Assert.False(string.IsNullOrWhiteSpace(harness.GoogleTokenService.LastCodeVerifier));

        var stored = await harness.TokenStorage.GetTokensAsync("google:alice", ct);
        Assert.Equal("exchange-auth-code-123", stored.AccessToken);
        Assert.Equal("refresh-auth-code-123", stored.RefreshToken);
    }

    [Fact]
    public async Task HandleCallback_RejectsMissingCookieStateMismatchAndCrossUserSwap()
    {
        using var harness = new OAuthTestHarness(useSqliteTracksStore: true);
        var handler = harness.CallbackHandler;
        var ct = TestContext.Current.CancellationToken;

        var challenge = await handler.CreateConnectChallengeAsync("google:alice", "alice@example.com", ct);
        var state = QueryHelpers.ParseQuery(new Uri(challenge.AuthorizationUrl).Query)["state"].ToString();

        var missingCookie = await handler.HandleCallbackAsync(
            new OAuthCallbackRequest("google:alice", null, "code", state, null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", missingCookie);

        var stateMismatch = await handler.HandleCallbackAsync(
            new OAuthCallbackRequest("google:alice", challenge.ProtectedTicket, "code", "wrong-state", null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", stateMismatch);

        var crossUser = await handler.HandleCallbackAsync(
            new OAuthCallbackRequest("google:bob", challenge.ProtectedTicket, "code", state, null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", crossUser);

        var unauth = await handler.HandleCallbackAsync(
            new OAuthCallbackRequest(null, challenge.ProtectedTicket, "code", state, null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=signin", unauth);

        Assert.Equal(0, harness.GoogleTokenService.ExchangeCalls);
    }

    [Fact]
    public async Task DisconnectAsync_RevokesAndClearsOnlyCallerTokensAndTracks_EvenIfRevokeFails()
    {
        using var harness = new OAuthTestHarness(useSqliteTracksStore: true);
        var ct = TestContext.Current.CancellationToken;
        harness.GoogleTokenService.OnRevoke = (_, _) => throw new HttpRequestException("Upstream Google 500");
        harness.TokenStorage
            .Seed("google:alice", "access-a", "refresh-a", DateTime.UtcNow.AddHours(1))
            .Seed("google:bob", "access-b", "refresh-b", DateTime.UtcNow.AddHours(1));

        await harness.TracksStore.SaveAsync(
            "google:alice",
            YoutubeDataBuilder.Saved(tracks: YoutubeDataBuilder.Track("a1", "Alice Song")),
            ct);
        await harness.TracksStore.SaveAsync(
            "google:bob",
            YoutubeDataBuilder.Saved(tracks: YoutubeDataBuilder.Track("b1", "Bob Song")),
            ct);

        await harness.CallbackHandler.DisconnectAsync("google:alice", ct);

        Assert.Equal(1, harness.GoogleTokenService.RevokeCalls);
        Assert.Equal("refresh-a", harness.GoogleTokenService.LastRevokedToken);

        var aliceTokens = await harness.TokenStorage.GetTokensAsync("google:alice", ct);
        var bobTokens = await harness.TokenStorage.GetTokensAsync("google:bob", ct);
        Assert.Null(aliceTokens.AccessToken);
        Assert.Null(aliceTokens.RefreshToken);
        Assert.Equal("access-b", bobTokens.AccessToken);

        var aliceTracks = await harness.TracksStore.LoadAsync("google:alice", ct);
        var bobTracks = await harness.TracksStore.LoadAsync("google:bob", ct);
        Assert.Empty(aliceTracks.Tracks);
        Assert.Single(bobTracks.Tracks);
    }
}

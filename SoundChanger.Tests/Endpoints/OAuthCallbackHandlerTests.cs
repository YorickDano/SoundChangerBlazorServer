using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Endpoints;

namespace SoundChanger.Tests.Endpoints;

public class OAuthCallbackHandlerTests
{
    private static GoogleOAuthSettings DefaultSettings => new()
    {
        ClientId = "client-id",
        ClientSecret = "client-secret",
        RedirectUri = "https://localhost:7242/oauthcallback",
        AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth",
        TokenUrl = "https://oauth2.googleapis.com/token",
        Scope = "https://www.googleapis.com/auth/youtube.readonly"
    };

    [Fact]
    public async Task CreateAndHandleCallback_ExchangesWithPkceVerifierAndStoresUnderCurrentUser()
    {
        using var temp = new TempDirectory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var tokenService = new FakeGoogleTokenService();
        var tokenStorage = new FakeTokenStorageService();
        using var tracksStore = new YoutubeTracksStore(temp.File("cache.db"));
        var protector = new OAuthFlowProtector(new EphemeralDataProtectionProvider(), clock);
        var handler = new OAuthCallbackHandler(
            Options.Create(DefaultSettings),
            protector,
            tokenService,
            tokenStorage,
            tracksStore,
            clock);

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
        Assert.Equal(1, tokenService.ExchangeCalls);
        Assert.Equal("auth-code-123", tokenService.LastCode);
        Assert.False(string.IsNullOrWhiteSpace(tokenService.LastCodeVerifier));

        var stored = await tokenStorage.GetTokensAsync("google:alice", ct);
        Assert.Equal("exchange-auth-code-123", stored.AccessToken);
        Assert.Equal("refresh-auth-code-123", stored.RefreshToken);
    }

    [Fact]
    public async Task HandleCallback_RejectsMissingCookieStateMismatchAndCrossUserSwap()
    {
        using var temp = new TempDirectory();
        var clock = new FakeTimeProvider();
        var tokenService = new FakeGoogleTokenService();
        var tokenStorage = new FakeTokenStorageService();
        using var tracksStore = new YoutubeTracksStore(temp.File("cache.db"));
        var protector = new OAuthFlowProtector(new EphemeralDataProtectionProvider(), clock);
        var handler = new OAuthCallbackHandler(
            Options.Create(DefaultSettings),
            protector,
            tokenService,
            tokenStorage,
            tracksStore,
            clock);

        var ct = TestContext.Current.CancellationToken;
        var challenge = await handler.CreateConnectChallengeAsync("google:alice", "alice@example.com", ct);
        var state = QueryHelpers.ParseQuery(new Uri(challenge.AuthorizationUrl).Query)["state"].ToString();

        // Missing cookie
        var missingCookie = await handler.HandleCallbackAsync(
            new OAuthCallbackRequest("google:alice", null, "code", state, null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", missingCookie);

        // State mismatch
        var stateMismatch = await handler.HandleCallbackAsync(
            new OAuthCallbackRequest("google:alice", challenge.ProtectedTicket, "code", "wrong-state", null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", stateMismatch);

        // Cross-user swap (Bob tries to submit Alice's cookie/state)
        var crossUser = await handler.HandleCallbackAsync(
            new OAuthCallbackRequest("google:bob", challenge.ProtectedTicket, "code", state, null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=state", crossUser);

        // Unauthenticated
        var unauth = await handler.HandleCallbackAsync(
            new OAuthCallbackRequest(null, challenge.ProtectedTicket, "code", state, null), ct);
        Assert.Equal("/youtubemusic?auth=failed&reason=signin", unauth);

        Assert.Equal(0, tokenService.ExchangeCalls);
    }

    [Fact]
    public async Task DisconnectAsync_RevokesAndClearsOnlyCallerTokensAndTracks_EvenIfRevokeFails()
    {
        using var temp = new TempDirectory();
        var ct = TestContext.Current.CancellationToken;
        var tokenService = new FakeGoogleTokenService
        {
            OnRevoke = (_, _) => throw new HttpRequestException("Upstream Google 500")
        };
        var tokenStorage = new FakeTokenStorageService();
        tokenStorage.Seed("google:alice", "access-a", "refresh-a", DateTime.UtcNow.AddHours(1));
        tokenStorage.Seed("google:bob", "access-b", "refresh-b", DateTime.UtcNow.AddHours(1));

        using var tracksStore = new YoutubeTracksStore(temp.File("cache.db"));
        await tracksStore.SaveAsync("google:alice", new SavedYoutubeTracks
        {
            Tracks = { new YoutubeTrack { Id = "a1", Title = "Alice Song" } }
        }, ct);
        await tracksStore.SaveAsync("google:bob", new SavedYoutubeTracks
        {
            Tracks = { new YoutubeTrack { Id = "b1", Title = "Bob Song" } }
        }, ct);

        var handler = new OAuthCallbackHandler(
            Options.Create(DefaultSettings),
            new OAuthFlowProtector(new EphemeralDataProtectionProvider()),
            tokenService,
            tokenStorage,
            tracksStore);

        await handler.DisconnectAsync("google:alice", ct);

        Assert.Equal(1, tokenService.RevokeCalls);
        Assert.Equal("refresh-a", tokenService.LastRevokedToken);

        var aliceTokens = await tokenStorage.GetTokensAsync("google:alice", ct);
        var bobTokens = await tokenStorage.GetTokensAsync("google:bob", ct);
        Assert.Null(aliceTokens.AccessToken);
        Assert.Null(aliceTokens.RefreshToken);
        Assert.Equal("access-b", bobTokens.AccessToken);

        var aliceTracks = await tracksStore.LoadAsync("google:alice", ct);
        var bobTracks = await tracksStore.LoadAsync("google:bob", ct);
        Assert.Empty(aliceTracks.Tracks);
        Assert.Single(bobTracks.Tracks);
    }
}

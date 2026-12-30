using System.Net;
using System.Security.Claims;
using Google.Apis.Auth.OAuth2.Flows;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChanger.Tests.Testing.Http;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChanger.Tests.Security;

public class YoutubeConsentHandlerTests
{
    private static readonly string ValidTokenJson =
        $$"""{"access_token":"yt-access","refresh_token":"yt-refresh","expires_in":3600,"scope":"openid {{YoutubeScopes.ReadOnly}}"}""";

    [Fact]
    public async Task StoresTokens_WhenScopeGrantedAndSameUser()
    {
        var clock = TestClock.Create();
        using var db = new TestSqliteDatabase("consent-store.db");
        var store = db.CreateOAuthTokenStore(clock: clock);
        using var harness = CreateConsentHarness("google:123", store, clock);
        var httpContext = harness.CreateHttpContext();

        var props = new AuthenticationProperties();
        props.Items[AuthConstants.YoutubeConsentUserIdItem] = "google:123";
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "123")], AuthConstants.YoutubeConsentScheme);
        var ctx = harness.CreateTicketContext(httpContext, identity, """{"id":"123"}""", props, ValidTokenJson);

        await harness.YoutubeConsentEvents.CreatingTicket(ctx);

        Assert.Null(ctx.Result);
        var saved = await store.GetTokensAsync("google:123", TestContext.Current.CancellationToken);
        Assert.NotNull(saved);
        Assert.Equal("yt-access", saved.AccessToken);
        Assert.Equal("yt-refresh", saved.RefreshToken);
        Assert.Equal(clock.GetUtcNow().AddHours(1), saved.ExpiresAtUtc);
    }

    [Fact]
    public async Task Reconnect_AfterKeyReset_AccessOnlyResponseReplacesUnreadableRefreshToken()
    {
        const string userId = "google:123";
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestSqliteDatabase("consent-key-reset.db");
        var oldStore = db.CreateOAuthTokenStore(clock: clock);
        await oldStore.StoreTokensAsync(userId, "old-access", "old-refresh", clock.GetUtcNow(), null, ct);

        // Simulate key ring reset: new EphemeralDataProtectionProvider cannot decrypt old-refresh.
        var newStore = db.CreateOAuthTokenStore(clock: clock);
        using var harness = CreateConsentHarness(userId, newStore, clock);
        var httpContext = harness.CreateHttpContext();

        var props = new AuthenticationProperties();
        props.Items[AuthConstants.YoutubeConsentUserIdItem] = userId;
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "123")], AuthConstants.YoutubeConsentScheme);
        var tokenJson = $$"""{"access_token":"fresh-access","expires_in":3600,"scope":"openid {{YoutubeScopes.ReadOnly}}"}""";
        var ctx = harness.CreateTicketContext(httpContext, identity, """{"id":"123"}""", props, tokenJson);

        await harness.YoutubeConsentEvents.CreatingTicket(ctx);

        Assert.Null(ctx.Result);
        var saved = await newStore.GetTokensAsync(userId, ct);
        Assert.NotNull(saved);
        Assert.Equal("fresh-access", saved.AccessToken);
        Assert.Null(saved.RefreshToken);
    }

    [Fact]
    public async Task Fails_WhenDifferentGoogleAccount_AndRevokes()
    {
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestSqliteDatabase("consent-diff-account.db");
        var store = db.CreateOAuthTokenStore(clock: clock);
        var revokeCalls = 0;
        using var flow = StubGoogleAuthFlowFactory.Create(_ =>
        {
            Interlocked.Increment(ref revokeCalls);
            return HttpTestResponses.Status(HttpStatusCode.OK);
        });
        using var harness = CreateConsentHarness("google:alice", store, clock, flow);
        var httpContext = harness.CreateHttpContext();

        var props = new AuthenticationProperties();
        props.Items[AuthConstants.YoutubeConsentUserIdItem] = "google:alice";
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "bob")], AuthConstants.YoutubeConsentScheme);
        var ctx = harness.CreateTicketContext(httpContext, identity, """{"id":"bob"}""", props, ValidTokenJson);

        await harness.YoutubeConsentEvents.CreatingTicket(ctx);

        Assert.Equal(OAuthCallbackFeedback.ReasonAccount, ctx.Result?.Failure?.Message);
        Assert.False(await store.HasTokensAsync("google:alice", ct));
        Assert.False(await store.HasTokensAsync("google:bob", ct));
        Assert.Equal(1, revokeCalls);
    }

    [Fact]
    public async Task Fails_WhenScopeMissing_AndRevokes()
    {
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestSqliteDatabase("consent-missing-scope.db");
        var store = db.CreateOAuthTokenStore(clock: clock);
        var revokeCalls = 0;
        using var flow = StubGoogleAuthFlowFactory.Create(_ =>
        {
            Interlocked.Increment(ref revokeCalls);
            return HttpTestResponses.Status(HttpStatusCode.OK);
        });
        using var harness = CreateConsentHarness("google:123", store, clock, flow);
        var httpContext = harness.CreateHttpContext();

        var props = new AuthenticationProperties();
        props.Items[AuthConstants.YoutubeConsentUserIdItem] = "google:123";
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "123")], AuthConstants.YoutubeConsentScheme);
        const string noYoutubeScopeJson = """{"access_token":"yt-access","refresh_token":"yt-refresh","expires_in":3600,"scope":"openid email"}""";
        var ctx = harness.CreateTicketContext(httpContext, identity, """{"id":"123"}""", props, noYoutubeScopeJson);

        await harness.YoutubeConsentEvents.CreatingTicket(ctx);

        Assert.Equal(OAuthCallbackFeedback.ReasonScope, ctx.Result?.Failure?.Message);
        Assert.False(await store.HasTokensAsync("google:123", ct));
        Assert.Equal(1, revokeCalls);
    }

    [Fact]
    public async Task Fails_WhenCookieUserDiffersFromStateUser_WithoutRevokingGrant()
    {
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestSqliteDatabase("consent-diff-cookie.db");
        var store = db.CreateOAuthTokenStore(clock: clock);
        var revokeCalls = 0;
        using var flow = StubGoogleAuthFlowFactory.Create(_ =>
        {
            Interlocked.Increment(ref revokeCalls);
            return HttpTestResponses.Status(HttpStatusCode.OK);
        });
        using var harness = CreateConsentHarness("google:bob", store, clock, flow);
        var httpContext = harness.CreateHttpContext();

        var props = new AuthenticationProperties();
        props.Items[AuthConstants.YoutubeConsentUserIdItem] = "google:alice";
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], AuthConstants.YoutubeConsentScheme);
        var ctx = harness.CreateTicketContext(httpContext, identity, """{"id":"alice"}""", props, ValidTokenJson);

        await harness.YoutubeConsentEvents.CreatingTicket(ctx);

        Assert.Equal(OAuthCallbackFeedback.ReasonSignIn, ctx.Result?.Failure?.Message);
        Assert.False(await store.HasTokensAsync("google:alice", ct));
        Assert.False(await store.HasTokensAsync("google:bob", ct));
        Assert.Equal(0, revokeCalls);
    }

    [Fact]
    public async Task TicketReceived_SkipsSignIn()
    {
        var authService = Substitute.For<IAuthenticationService>();
        using var harness = new GoogleSignInTestHarness(authService: authService);
        var httpContext = harness.CreateHttpContext();
        var scheme = new AuthenticationScheme(AuthConstants.YoutubeConsentScheme, null, typeof(OAuthHandler<OAuthOptions>));
        var ticketContext = new TicketReceivedContext(httpContext, scheme, new OAuthOptions(), new AuthenticationTicket(new ClaimsPrincipal(), scheme.Name));

        await harness.YoutubeConsentEvents.TicketReceived(ticketContext);

        Assert.True(ticketContext.Result?.Handled == true);
        Assert.Equal("/youtubemusic?auth=ok", httpContext.Response.Headers.Location.ToString());
        await authService.DidNotReceiveWithAnyArgs().SignInAsync(default!, default, default!, default);
    }

    [Theory]
    [InlineData(OAuthCallbackFeedback.ReasonSignIn, OAuthCallbackFeedback.ReasonSignIn)]
    [InlineData(OAuthCallbackFeedback.ReasonAccount, OAuthCallbackFeedback.ReasonAccount)]
    [InlineData(OAuthCallbackFeedback.ReasonScope, OAuthCallbackFeedback.ReasonScope)]
    [InlineData("The oauth state was missing or invalid.", OAuthCallbackFeedback.ReasonState)]
    [InlineData("Correlation failed.", OAuthCallbackFeedback.ReasonState)]
    [InlineData("Access was denied by the resource owner or by the remote server.", OAuthCallbackFeedback.ReasonDenied)]
    [InlineData("OAuth token endpoint failure: invalid_client", OAuthCallbackFeedback.ReasonExchange)]
    public async Task RemoteFailure_MapsReasonsAndNeverLogsRawUserIdOrErrorDetails(string failureMessage, string expectedReason)
    {
        const string sensitiveUserId = "google:secret-user-99";
        var logged = new List<string>();
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        logger.When(x => x.Log(
                Arg.Any<LogLevel>(),
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()))
            .Do(call => logged.Add(call.ArgAt<object>(2)?.ToString() ?? ""));
        var loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);

        using var harness = new GoogleSignInTestHarness(loggerFactory: loggerFactory);
        var httpContext = harness.CreateHttpContext();
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, sensitiveUserId),
            new Claim(ClaimTypes.Email, "secret@example.com")
        ], CookieAuthenticationDefaults.AuthenticationScheme));
        var scheme = new AuthenticationScheme(AuthConstants.YoutubeConsentScheme, null, typeof(OAuthHandler<OAuthOptions>));
        var failureContext = new RemoteFailureContext(httpContext, scheme, new OAuthOptions(), new AuthenticationFailureException(failureMessage));

        await harness.YoutubeConsentEvents.RemoteFailure(failureContext);

        Assert.True(failureContext.Result?.Handled == true);
        Assert.Equal($"/youtubemusic?auth=failed&reason={expectedReason}", httpContext.Response.Headers.Location.ToString());
        Assert.Contains(logged, line => line.Contains(expectedReason, StringComparison.Ordinal));
        Assert.All(logged, line => Assert.DoesNotContain("invalid_client", line, StringComparison.Ordinal));
        Assert.All(logged, line => Assert.DoesNotContain(sensitiveUserId, line, StringComparison.Ordinal));
    }

    private static GoogleSignInTestHarness CreateConsentHarness(
        string? signedInUserId,
        IOAuthTokenStore store,
        Microsoft.Extensions.Time.Testing.FakeTimeProvider clock,
        IAuthorizationCodeFlow? flow = null)
    {
        var authService = Substitute.For<IAuthenticationService>();
        var result = string.IsNullOrWhiteSpace(signedInUserId)
            ? AuthenticateResult.NoResult()
            : AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, signedInUserId),
                    new Claim(ClaimTypes.Email, "user@example.com")
                ], CookieAuthenticationDefaults.AuthenticationScheme)),
                CookieAuthenticationDefaults.AuthenticationScheme));
        authService.AuthenticateAsync(
            Arg.Any<Microsoft.AspNetCore.Http.HttpContext>(),
            CookieAuthenticationDefaults.AuthenticationScheme).Returns(result);

        return new GoogleSignInTestHarness(
            clock: clock,
            tokenStore: store,
            oauthFlow: flow,
            authService: authService);
    }
}

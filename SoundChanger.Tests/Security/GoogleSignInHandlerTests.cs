using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using NSubstitute;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class GoogleSignInHandlerTests
{
    [Fact]
    public async Task HandleCreatingTicketAsync_AdoptsGuestWorkspace_AndDeletesGuestCookie()
    {
        using var harness = new GoogleSignInTestHarness();

        var guestWs = harness.WorkspaceManager.CreateGuestWorkspace(out var guestKey);
        harness.WorkspaceManager.AddTextFile(guestWs, "track.mp3", "guest-audio");
        var movedRaised = 0;
        guestWs.Moved += () => Interlocked.Increment(ref movedRaised);

        var httpContext = harness.CreateHttpContext();
        var completedCallbacks = new List<Func<Task>>();
        httpContext.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(
            new TrackingHttpResponseFeature(completedCallbacks));
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "123456"),
            new Claim(ClaimTypes.Email, "alice@example.com"),
            new Claim(ClaimTypes.Name, "Alice")
        ], "Google");
        var properties = new AuthenticationProperties();
        properties.Items[GoogleSignInHandler.GuestWorkspaceItemKey] = guestKey;

        var context = harness.CreateTicketContext(
            httpContext,
            identity,
            """{"sub":"123456","email_verified":true,"picture":"https://img.example/alice.png"}""",
            properties);

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.Null(context.Result);
        Assert.Equal("google:123456", identity.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        Assert.Equal("https://img.example/alice.png", identity.FindFirst(AuthConstants.AvatarUrlClaim)?.Value);

        var userWs = harness.WorkspaceManager.Instance.GetOrCreate(WorkspaceKey.ForUser("google:123456"));
        Assert.Single(userWs.AudioService.GetTracks());
        Assert.Null(userWs.AdoptionNotice);
        Assert.True(harness.WorkspaceManager.Instance.IsGuestKeyRevoked(guestKey));
        Assert.False(Directory.Exists(guestWs.RootPath));
        Assert.Contains("sc_ws=", httpContext.Response.Headers.SetCookie.ToString());

        // Moved must not fire before the sign-in response completes and sets sc_auth.
        Assert.Equal(0, movedRaised);
        foreach (var callback in completedCallbacks)
        {
            await callback();
        }

        Assert.Equal(1, movedRaised);
    }

    [Fact]
    public async Task HandleCreatingTicketAsync_DeletesGuestCookieEvenWithoutGuestWorkspaceItem()
    {
        using var harness = new GoogleSignInTestHarness();
        var httpContext = harness.CreateHttpContext();
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "999"),
            new Claim(ClaimTypes.Email, "bob@example.com")
        ], "Google");

        var context = harness.CreateTicketContext(httpContext, identity, """{"sub":"999","verified_email":true}""");

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.Contains("sc_ws=", httpContext.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task HandleCreatingTicketAsync_RejectsNonAllowlistedEmail()
    {
        using var harness = new GoogleSignInTestHarness(o => o.AllowedEmails = ["owner@example.com"]);
        var httpContext = harness.CreateHttpContext();
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "blocked-sub"),
            new Claim(ClaimTypes.Email, "intruder@example.com")
        ], "Google");

        var context = harness.CreateTicketContext(httpContext, identity, """{"sub":"blocked-sub","email_verified":true}""");

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.NotNull(context.Result?.Failure);
        Assert.True(httpContext.Items.ContainsKey(GoogleSignInHandler.DeniedReasonItemKey));
    }

    [Theory]
    [InlineData("""{"sub":"unverified-sub"}""")]
    [InlineData("""{"sub":"unverified-sub","email_verified":false}""")]
    [InlineData("""{"sub":"unverified-sub","verified_email":false}""")]
    public async Task HandleCreatingTicketAsync_RejectsUnverifiedEmail(string userJson)
    {
        using var harness = new GoogleSignInTestHarness(o => o.AllowedEmails = ["owner@example.com"]);
        var httpContext = harness.CreateHttpContext();
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "unverified-sub"),
            new Claim(ClaimTypes.Email, "owner@example.com")
        ], "Google");

        var context = harness.CreateTicketContext(httpContext, identity, userJson);

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.NotNull(context.Result?.Failure);
        Assert.True(httpContext.Items.ContainsKey(GoogleSignInHandler.DeniedReasonItemKey));
    }

    [Fact]
    public async Task ValidateCookiePrincipalAsync_RejectsPrincipalRemovedFromAllowlist()
    {
        using var harness = new GoogleSignInTestHarness(o => o.AllowedEmails = ["owner@example.com"]);
        var authService = Substitute.For<IAuthenticationService>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        var httpContext = harness.CreateHttpContext();
        var baseServices = httpContext.RequestServices;
        serviceProvider.GetService(Arg.Any<Type>()).Returns(call =>
        {
            var type = call.Arg<Type>();
            return type == typeof(IAuthenticationService) ? authService : baseServices.GetService(type);
        });
        httpContext.RequestServices = serviceProvider;

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "google:removed"),
            new Claim(ClaimTypes.Email, "removed@example.com")
        ], CookieAuthenticationDefaults.AuthenticationScheme));
        var ticket = new AuthenticationTicket(principal, CookieAuthenticationDefaults.AuthenticationScheme);
        var scheme = new AuthenticationScheme(
            CookieAuthenticationDefaults.AuthenticationScheme,
            null,
            typeof(CookieAuthenticationHandler));
        var context = new CookieValidatePrincipalContext(httpContext, scheme, new CookieAuthenticationOptions(), ticket);

        await GoogleSignInHandler.ValidateCookiePrincipalAsync(context);

        Assert.Null(context.Principal);
        await authService.Received(1).SignOutAsync(
            httpContext,
            CookieAuthenticationDefaults.AuthenticationScheme,
            Arg.Any<AuthenticationProperties?>());
    }

    [Fact]
    public async Task HandleCreatingTicketAsync_AddsAuthTimeClaim()
    {
        var clock = SoundChanger.Tests.Testing.Fakes.TestClock.Create();
        using var harness = new GoogleSignInTestHarness(clock: clock);
        var httpContext = harness.CreateHttpContext();
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "321"),
            new Claim(ClaimTypes.Email, "alice@example.com")
        ], "Google");

        var context = harness.CreateTicketContext(httpContext, identity, """{"sub":"321","email_verified":true}""");

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.Null(context.Result);
        var expected = clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        Assert.Equal(expected, identity.FindFirst(AuthConstants.AuthTimeClaim)?.Value);
    }

    [Fact]
    public async Task ValidateCookiePrincipalAsync_RevokedUser_Rejects()
    {
        var clock = SoundChanger.Tests.Testing.Fakes.TestClock.Create();
        var cutoffs = new SoundChanger.Tests.Testing.Fakes.FakeSessionCutoffStore();
        var issuedAt = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(10));
        await cutoffs.RevokeAllAsync("google:revoked", clock.GetUtcNow(), TestContext.Current.CancellationToken);

        var authService = Substitute.For<IAuthenticationService>();
        using var harness = new GoogleSignInTestHarness(clock: clock, authService: authService, sessionCutoffStore: cutoffs);
        var context = CreateValidatePrincipalContext(harness, "google:revoked", "revoked@example.com", issuedAt);

        await GoogleSignInHandler.ValidateCookiePrincipalAsync(context);

        Assert.Null(context.Principal);
        await authService.Received(1).SignOutAsync(
            context.HttpContext,
            CookieAuthenticationDefaults.AuthenticationScheme,
            Arg.Any<AuthenticationProperties?>());
    }

    [Fact]
    public async Task ValidateCookiePrincipalAsync_MissingAuthTime_Rejects()
    {
        var clock = SoundChanger.Tests.Testing.Fakes.TestClock.Create();
        var authService = Substitute.For<IAuthenticationService>();
        using var harness = new GoogleSignInTestHarness(clock: clock, authService: authService);
        var context = CreateValidatePrincipalContext(harness, "google:legacy", "legacy@example.com", authTime: null);

        await GoogleSignInHandler.ValidateCookiePrincipalAsync(context);

        Assert.Null(context.Principal);
        await authService.Received(1).SignOutAsync(
            context.HttpContext,
            CookieAuthenticationDefaults.AuthenticationScheme,
            Arg.Any<AuthenticationProperties?>());
    }

    [Fact]
    public async Task ValidateCookiePrincipalAsync_ExpiredSession_Rejects()
    {
        var clock = SoundChanger.Tests.Testing.Fakes.TestClock.Create();
        var issuedAt = clock.GetUtcNow().AddDays(-31);
        var authService = Substitute.For<IAuthenticationService>();
        using var harness = new GoogleSignInTestHarness(
            clock: clock,
            authService: authService,
            configureWorkspace: o => o.MaxSessionLifetimeDays = 30);
        var context = CreateValidatePrincipalContext(harness, "google:expired", "expired@example.com", issuedAt);

        await GoogleSignInHandler.ValidateCookiePrincipalAsync(context);

        Assert.Null(context.Principal);
        await authService.Received(1).SignOutAsync(
            context.HttpContext,
            CookieAuthenticationDefaults.AuthenticationScheme,
            Arg.Any<AuthenticationProperties?>());
    }

    private static CookieValidatePrincipalContext CreateValidatePrincipalContext(
        GoogleSignInTestHarness harness,
        string userId,
        string email,
        DateTimeOffset? authTime)
    {
        var httpContext = harness.CreateHttpContext();
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Email, email)
        };
        if (authTime is { } value)
        {
            claims.Add(new Claim(
                AuthConstants.AuthTimeClaim,
                value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        var ticket = new AuthenticationTicket(principal, CookieAuthenticationDefaults.AuthenticationScheme);
        var scheme = new AuthenticationScheme(
            CookieAuthenticationDefaults.AuthenticationScheme,
            null,
            typeof(CookieAuthenticationHandler));
        return new CookieValidatePrincipalContext(httpContext, scheme, new CookieAuthenticationOptions(), ticket);
    }

    [Theory]
    [InlineData(false, "/?auth=failed")]
    [InlineData(true, "/auth/error?reason=failed")]
    public async Task HandleRemoteFailureAsync_AvoidsRedirectLoopWhenRequireSignInEnabled(
        bool requireSignIn,
        string expectedLocation)
    {
        using var harness = new GoogleSignInTestHarness(o => o.RequireSignIn = requireSignIn);
        var httpContext = harness.CreateHttpContext();
        var failureContext = harness.CreateRemoteFailureContext(httpContext);

        await GoogleSignInHandler.HandleRemoteFailureAsync(failureContext);

        Assert.True(failureContext.Result?.Handled == true);
        Assert.Equal(expectedLocation, httpContext.Response.Headers.Location.ToString());
    }

    [Fact]
    public async Task HandleCreatingTicketAsync_AndRemoteFailure_LogWarningsWithoutRawEmail()
    {
        var messages = new List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)>();
        var logger = new RecordingLogger(messages);
        var loggerFactory = NSubstitute.Substitute.For<Microsoft.Extensions.Logging.ILoggerFactory>();
        loggerFactory.CreateLogger(NSubstitute.Arg.Any<string>()).Returns(logger);

        using var harness = new GoogleSignInTestHarness(
            o => o.AllowedEmails = ["owner@example.com"],
            loggerFactory);
        var httpContext = harness.CreateHttpContext();
        const string deniedEmail = "intruder@example.com";
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "blocked-sub"),
            new Claim(ClaimTypes.Email, deniedEmail)
        ], "Google");

        var ticketContext = harness.CreateTicketContext(httpContext, identity, """{"sub":"blocked-sub","email_verified":true}""");
        await GoogleSignInHandler.HandleCreatingTicketAsync(ticketContext);

        var failureContext = harness.CreateRemoteFailureContext(httpContext);
        await GoogleSignInHandler.HandleRemoteFailureAsync(failureContext);

        Assert.Equal(2, messages.Count(m => m.Level == Microsoft.Extensions.Logging.LogLevel.Warning));
        Assert.All(messages, m => Assert.DoesNotContain(deniedEmail, m.Message, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(messages, m => m.Message.Contains("sha256=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HandleCreatingTicketAsync_AdoptionThrows_StillSignsInAndDeletesGuestCookie()
    {
        var messages = new List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)>();
        var logger = new RecordingLogger(messages);
        var loggerFactory = Substitute.For<Microsoft.Extensions.Logging.ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);

        var failingManager = Substitute.For<IUserWorkspaceManager>();
        failingManager
            .MoveGuestWorkspaceToUserAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<GuestAdoptionResult>>(_ => Task.FromException<GuestAdoptionResult>(new IOException("disk error")));

        using var harness = new GoogleSignInTestHarness(
            loggerFactory: loggerFactory,
            workspaceManager: failingManager);

        var httpContext = harness.CreateHttpContext();
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "555"),
            new Claim(ClaimTypes.Email, "alice@example.com")
        ], "Google");
        var properties = new AuthenticationProperties();
        properties.Items[GoogleSignInHandler.GuestWorkspaceItemKey] = WorkspaceKey.CreateGuest();

        var context = harness.CreateTicketContext(
            httpContext,
            identity,
            """{"sub":"555","email_verified":true}""",
            properties);

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.Null(context.Result);
        Assert.Equal("google:555", identity.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        Assert.Contains("sc_ws=", httpContext.Response.Headers.SetCookie.ToString());
        Assert.Contains(messages, m => m.Level == Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Fact]
    public async Task HandleCreatingTicketAsync_BusyGuest_CompletesSignInWithDeferredAdoption()
    {
        var clock = SoundChanger.Tests.Testing.Fakes.TestClock.Create();
        using var harness = new GoogleSignInTestHarness(clock: clock);

        var guestWs = harness.WorkspaceManager.CreateGuestWorkspace(out var guestKey);
        harness.WorkspaceManager.AddTextFile(guestWs, "inflight.mp3", "guest-audio");
        var reservation = guestWs.ReserveWrite(0, Path.Combine(guestWs.RootPath, "active.mp3"));

        var httpContext = harness.CreateHttpContext();
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "777"),
            new Claim(ClaimTypes.Email, "busy@example.com")
        ], "Google");
        var properties = new AuthenticationProperties();
        properties.Items[GoogleSignInHandler.GuestWorkspaceItemKey] = guestKey;

        var context = harness.CreateTicketContext(
            httpContext,
            identity,
            """{"sub":"777","email_verified":true}""",
            properties);

        try
        {
            await GoogleSignInHandler.HandleCreatingTicketAsync(context);

            Assert.Null(context.Result);
            Assert.Contains("sc_ws=", httpContext.Response.Headers.SetCookie.ToString());
            Assert.True(harness.WorkspaceManager.Instance.TryGet(guestKey, out _));

            var userWs = harness.WorkspaceManager.Instance.GetOrCreate(WorkspaceKey.ForUser("google:777"));
            Assert.Equal(GuestAdoptionStatus.Deferred, userWs.AdoptionNotice?.Status);
        }
        finally
        {
            reservation.Dispose();
        }

        var pending = harness.WorkspaceManager.Instance.GetPendingAdoptionTask(guestKey);
        Assert.NotNull(pending);
        clock.Advance(TimeSpan.FromSeconds(1));
        await pending;

        var finalUserWs = harness.WorkspaceManager.Instance.GetOrCreate(WorkspaceKey.ForUser("google:777"));
        Assert.Single(finalUserWs.AudioService.GetTracks());
        Assert.Equal(GuestAdoptionStatus.Completed, finalUserWs.AdoptionNotice?.Status);
    }

    [Fact]
    public async Task PlainSignIn_DoesNotTouchYoutubeTokens()
    {
        var clock = SoundChanger.Tests.Testing.Fakes.TestClock.Create();
        var tokenStore = new SoundChanger.Tests.Testing.Fakes.FakeOAuthTokenStore()
            .Seed("google:888", "existing-yt-access", "existing-yt-refresh", clock.GetUtcNow().AddHours(1));
        using var harness = new GoogleSignInTestHarness(clock: clock, tokenStore: tokenStore);
        var httpContext = harness.CreateHttpContext();
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "888"),
            new Claim(ClaimTypes.Email, "alice@example.com")
        ], "Google");

        var context = harness.CreateTicketContext(
            httpContext,
            identity,
            """{"sub":"888","email_verified":true}""",
            tokenJson: """{"access_token":"signin-token","refresh_token":"signin-refresh","expires_in":3600}""");

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.Null(context.Result);
        Assert.Equal(0, tokenStore.StoreCalls);
        Assert.Equal(0, tokenStore.ClearCalls);
        var stored = await tokenStore.GetTokensAsync("google:888", TestContext.Current.CancellationToken);
        Assert.NotNull(stored);
        Assert.Equal("existing-yt-access", stored.AccessToken);
    }

    private sealed class RecordingLogger(List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> entries)
        : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class TrackingHttpResponseFeature(List<Func<Task>> completedCallbacks)
        : Microsoft.AspNetCore.Http.Features.HttpResponseFeature
    {
        public override void OnCompleted(Func<object, Task> callback, object state) =>
            completedCallbacks.Add(() => callback(state));
    }
}

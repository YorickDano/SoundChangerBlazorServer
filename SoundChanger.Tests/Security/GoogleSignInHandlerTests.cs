using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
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
            """{"sub":"123456","picture":"https://img.example/alice.png"}""",
            properties);

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.Null(context.Result);
        Assert.Equal("google:123456", identity.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        Assert.Equal("https://img.example/alice.png", identity.FindFirst(AuthConstants.AvatarUrlClaim)?.Value);

        var userWs = harness.WorkspaceManager.Instance.GetOrCreate(WorkspaceKey.ForUser("google:123456"));
        Assert.Single(userWs.AudioService.GetTracks());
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

        var context = harness.CreateTicketContext(httpContext, identity, """{"sub":"999"}""");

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

        var context = harness.CreateTicketContext(httpContext, identity, """{"sub":"blocked-sub"}""");

        await GoogleSignInHandler.HandleCreatingTicketAsync(context);

        Assert.NotNull(context.Result?.Failure);
        Assert.True(httpContext.Items.ContainsKey(GoogleSignInHandler.DeniedReasonItemKey));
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

        var ticketContext = harness.CreateTicketContext(httpContext, identity, """{"sub":"blocked-sub"}""");
        await GoogleSignInHandler.HandleCreatingTicketAsync(ticketContext);

        var failureContext = harness.CreateRemoteFailureContext(httpContext);
        await GoogleSignInHandler.HandleRemoteFailureAsync(failureContext);

        Assert.Equal(2, messages.Count(m => m.Level == Microsoft.Extensions.Logging.LogLevel.Warning));
        Assert.All(messages, m => Assert.DoesNotContain(deniedEmail, m.Message, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(messages, m => m.Message.Contains("sha256=", StringComparison.Ordinal));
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

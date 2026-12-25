using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class WorkspaceIdentityMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_GuestWithoutCookie_MintsWorkspaceCookieAndAttachesUnauthenticatedClaims()
    {
        using var workspaces = new TestWorkspaceManager();
        using var container = CreateContainer(workspaces);
        var middleware = CreateMiddleware(container);
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.12");

        await middleware.InvokeAsync(context);

        Assert.False(context.User.Identity?.IsAuthenticated == true);
        var key = context.User.FindFirstValue(AuthConstants.WorkspaceKeyClaim);
        Assert.True(WorkspaceKey.IsGuest(key));
        Assert.Equal("198.51.100.12", context.User.FindFirstValue(AuthConstants.ClientIpClaim));
        Assert.Contains($"{AuthConstants.GetGuestWorkspaceCookieName(isDevelopment: false)}=", context.Response.Headers.SetCookie.ToString());
        Assert.Contains("Secure", context.Response.Headers.SetCookie.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvokeAsync_RevokedGuestKey_RotatesToNewGuestKey()
    {
        using var workspaces = new TestWorkspaceManager();
        var guestWs = workspaces.CreateGuestWorkspace(out var guestKey);
        var userKey = WorkspaceKey.ForUser("google:migrated");
        await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, TestContext.Current.CancellationToken);
        Assert.True(workspaces.Instance.IsGuestKeyRevoked(guestKey));

        using var container = CreateContainer(workspaces);
        var dp = container.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(AuthConstants.GuestWorkspaceCookieProtectorPurpose)
            .ToTimeLimitedDataProtector();
        var protectedKey = dp.Protect(guestKey, TimeSpan.FromDays(7));

        var middleware = CreateMiddleware(container);
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{AuthConstants.GetGuestWorkspaceCookieName(isDevelopment: false)}={Uri.EscapeDataString(protectedKey)}";

        await middleware.InvokeAsync(context);

        var assignedKey = context.User.FindFirstValue(AuthConstants.WorkspaceKeyClaim);
        Assert.True(WorkspaceKey.IsGuest(assignedKey));
        Assert.NotEqual(guestKey, assignedKey);
        Assert.Contains($"{AuthConstants.GetGuestWorkspaceCookieName(isDevelopment: false)}=", context.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task InvokeAsync_ExpiredGuestCookie_RotatesToNewGuestKey()
    {
        using var workspaces = new TestWorkspaceManager();
        using var container = CreateContainer(workspaces);
        var dp = container.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(AuthConstants.GuestWorkspaceCookieProtectorPurpose)
            .ToTimeLimitedDataProtector();
        var staleKey = WorkspaceKey.CreateGuest();
        var expiredCookie = dp.Protect(staleKey, TimeSpan.FromMilliseconds(1));
        await Task.Delay(TimeSpan.FromMilliseconds(25), TestContext.Current.CancellationToken);

        var middleware = CreateMiddleware(container);
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{AuthConstants.GetGuestWorkspaceCookieName(isDevelopment: false)}={Uri.EscapeDataString(expiredCookie)}";

        await middleware.InvokeAsync(context);

        var assignedKey = context.User.FindFirstValue(AuthConstants.WorkspaceKeyClaim);
        Assert.True(WorkspaceKey.IsGuest(assignedKey));
        Assert.NotEqual(staleKey, assignedKey);
    }

    [Fact]
    public async Task InvokeAsync_GuestCookiePastHalfLifetime_TriggersSlidingRefresh()
    {
        using var workspaces = new TestWorkspaceManager();
        var clock = TestClock.Create(DateTimeOffset.UtcNow.AddDays(4));
        using var container = CreateContainer(workspaces, timeProvider: clock);
        var dp = container.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(AuthConstants.GuestWorkspaceCookieProtectorPurpose)
            .ToTimeLimitedDataProtector();
        var guestKey = WorkspaceKey.CreateGuest();
        var protectedKey = dp.Protect(guestKey, TimeSpan.FromDays(7));

        var middleware = CreateMiddleware(container);
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{AuthConstants.GetGuestWorkspaceCookieName(isDevelopment: false)}={Uri.EscapeDataString(protectedKey)}";

        await middleware.InvokeAsync(context);

        Assert.Equal(guestKey, context.User.FindFirstValue(AuthConstants.WorkspaceKeyClaim));
        Assert.Contains($"{AuthConstants.GetGuestWorkspaceCookieName(isDevelopment: false)}=", context.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task InvokeAsync_BlazorRequestWithoutCookie_FlagsCookiesUnavailable()
    {
        using var workspaces = new TestWorkspaceManager();
        using var container = CreateContainer(workspaces);
        var middleware = CreateMiddleware(container);
        var context = new DefaultHttpContext();
        context.Request.Path = "/_blazor/negotiate";

        await middleware.InvokeAsync(context);

        Assert.Equal("true", context.User.FindFirstValue(AuthConstants.CookiesUnavailableClaim));
    }

    [Fact]
    public async Task InvokeAsync_AuthenticatedUser_AttachesUserWorkspaceKeyAndTouchesExistingWorkspace()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 10, 0, 0, TimeSpan.Zero));
        using var workspaces = new TestWorkspaceManager(clock);
        var existingWs = workspaces.CreateUserWorkspace("google:alice", out var expectedKey);

        clock.Advance(TimeSpan.FromMinutes(15));
        using var container = CreateContainer(workspaces);
        var middleware = CreateMiddleware(container);
        var context = new DefaultHttpContext
        {
            User = TestUsers.Authenticated("google:alice", "alice@example.com")
        };

        await middleware.InvokeAsync(context);

        Assert.Equal(expectedKey, CurrentUserClaims.TryRead(context.User)?.WorkspaceKey);
        Assert.Equal(clock.GetUtcNow(), ((UserWorkspace)existingWs).LastAccessedUtc);
    }

    [Fact]
    public async Task InvokeAsync_UnconfiguredProxyWithForwardedHeader_LogsWarningOnce()
    {
        using var workspaces = new TestWorkspaceManager();
        var logger = Substitute.For<ILogger<WorkspaceIdentityMiddleware>>();
        using var container = CreateContainer(workspaces, logger: logger, reverseProxyEnabled: false, rejectUnconfiguredForwardedHeaders: false);
        var middleware = CreateMiddleware(container);

        for (var i = 0; i < 2; i++)
        {
            var context = new DefaultHttpContext();
            context.Request.Headers["X-Forwarded-For"] = "203.0.113.1";
            context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1");
            await middleware.InvokeAsync(context);
        }

        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Theory]
    [InlineData(null, 403)]
    [InlineData(true, 403)]
    [InlineData(false, 200)]
    public async Task Production_UnconfiguredProxy_DefaultRejectsUnlessExplicitlyDisabled(bool? reject, int status)
    {
        using var workspaces = new TestWorkspaceManager();
        using var container = CreateContainer(
            workspaces,
            reverseProxyEnabled: false,
            rejectUnconfiguredForwardedHeaders: reject);
        var middleware = CreateMiddleware(container);
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.1";
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1");

        await middleware.InvokeAsync(context);

        Assert.Equal(status, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_UnconfiguredProxyWithRejectFlag_AllowsAuthRoutesAndDevelopmentEnv()
    {
        using var workspaces = new TestWorkspaceManager();
        using var prodContainer = CreateContainer(
            workspaces,
            reverseProxyEnabled: false,
            rejectUnconfiguredForwardedHeaders: true,
            environmentName: Environments.Production);
        var prodMiddleware = CreateMiddleware(prodContainer);

        var loginContext = new DefaultHttpContext();
        loginContext.Request.Path = "/auth/google/login";
        loginContext.Request.Headers["X-Forwarded-For"] = "203.0.113.1";
        await prodMiddleware.InvokeAsync(loginContext);
        Assert.Equal(StatusCodes.Status200OK, loginContext.Response.StatusCode);

        var callbackContext = new DefaultHttpContext();
        callbackContext.Request.Path = "/signin-google";
        callbackContext.Request.Headers["X-Forwarded-For"] = "203.0.113.1";
        await prodMiddleware.InvokeAsync(callbackContext);
        Assert.Equal(StatusCodes.Status200OK, callbackContext.Response.StatusCode);

        using var devContainer = CreateContainer(
            workspaces,
            reverseProxyEnabled: false,
            rejectUnconfiguredForwardedHeaders: true,
            environmentName: Environments.Development);
        var devMiddleware = CreateMiddleware(devContainer);
        var devContext = new DefaultHttpContext();
        devContext.Request.Headers["X-Forwarded-For"] = "203.0.113.1";
        await devMiddleware.InvokeAsync(devContext);
        Assert.Equal(StatusCodes.Status200OK, devContext.Response.StatusCode);
    }

    private static TestServiceContainer CreateContainer(
        TestWorkspaceManager workspaces,
        ILogger<WorkspaceIdentityMiddleware>? logger = null,
        bool reverseProxyEnabled = false,
        bool? rejectUnconfiguredForwardedHeaders = null,
        string environmentName = "Production",
        TimeProvider? timeProvider = null)
    {
        var env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(environmentName);

        var container = new TestServiceContainer()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IUserWorkspaceManager>(workspaces.Instance);
                services.AddSingleton(env);
                services.AddSingleton(Options.Create(new ReverseProxyOptions
                {
                    Enabled = reverseProxyEnabled,
                    RejectUnconfiguredForwardedHeaders = rejectUnconfiguredForwardedHeaders
                }));
                if (timeProvider is not null)
                {
                    services.AddSingleton(timeProvider);
                }
            });

        if (logger is not null)
        {
            container.Replace(logger);
        }

        return container;
    }

    private static WorkspaceIdentityMiddleware CreateMiddleware(TestServiceContainer container) =>
        ActivatorUtilities.CreateInstance<WorkspaceIdentityMiddleware>(
            container.Services,
            (RequestDelegate)(_ => Task.CompletedTask));
}

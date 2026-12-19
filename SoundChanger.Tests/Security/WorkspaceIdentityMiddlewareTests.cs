using System.Net;
using System.Security.Claims;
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
        Assert.Contains($"{AuthConstants.GuestWorkspaceCookieName}=", context.Response.Headers.SetCookie.ToString());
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

        Assert.Equal(expectedKey, context.User.FindFirstValue(AuthConstants.WorkspaceKeyClaim));
        Assert.Equal(clock.GetUtcNow(), ((UserWorkspace)existingWs).LastAccessedUtc);
    }

    [Fact]
    public async Task InvokeAsync_UnconfiguredProxyWithForwardedHeader_LogsWarningOnce()
    {
        using var workspaces = new TestWorkspaceManager();
        var logger = Substitute.For<ILogger<WorkspaceIdentityMiddleware>>();
        using var container = CreateContainer(workspaces, logger: logger, reverseProxyEnabled: false);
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

    [Fact]
    public async Task InvokeAsync_UnconfiguredProxyWithRejectFlag_RejectsGuestRequestsWith403()
    {
        using var workspaces = new TestWorkspaceManager();
        using var container = CreateContainer(
            workspaces,
            reverseProxyEnabled: false,
            rejectUnconfiguredForwardedHeaders: true);
        var middleware = CreateMiddleware(container);
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.1";
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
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
        bool rejectUnconfiguredForwardedHeaders = false,
        string environmentName = "Production")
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

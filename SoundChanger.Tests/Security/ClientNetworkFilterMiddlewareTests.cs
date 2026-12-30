using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Hosting;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

public class ClientNetworkFilterMiddlewareTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("192.168.1.42")]
    public async Task InvokeAsync_AllowsMatchingLoopbackAndLanAddresses(string ipText)
    {
        var called = false;
        var middleware = CreateMiddleware(["127.0.0.0/8", "::1/128", "192.168.1.0/24"], () => called = true);
        var context = CreateContext(IPAddress.Parse(ipText));

        await middleware.InvokeAsync(context);

        Assert.True(called);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_HandlesIpv4MappedIpv6Addresses()
    {
        var called = false;
        var middleware = CreateMiddleware(["10.0.0.0/8"], () => called = true);
        var context = CreateContext(IPAddress.Parse("10.1.2.3").MapToIPv6());

        await middleware.InvokeAsync(context);

        Assert.True(called);
    }

    [Fact]
    public async Task InvokeAsync_RejectsNonMatchingIpWith403()
    {
        var called = false;
        var middleware = CreateMiddleware(["127.0.0.0/8", "::1/128"], () => called = true);
        var context = CreateContext(IPAddress.Parse("203.0.113.55"));

        await middleware.InvokeAsync(context);

        Assert.False(called);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_EmptyAllowlist_RejectsRemoteRequest_AllowsLoopbackHealth()
    {
        var called = false;
        var middleware = CreateMiddleware([], () => called = true);

        var remoteContext = CreateContext(IPAddress.Parse("198.51.100.10"), "/");
        await middleware.InvokeAsync(remoteContext);
        Assert.False(called);
        Assert.Equal(StatusCodes.Status403Forbidden, remoteContext.Response.StatusCode);

        var healthContext = CreateContext(IPAddress.Loopback, "/health");
        await middleware.InvokeAsync(healthContext);
        Assert.True(called);
        Assert.Equal(StatusCodes.Status200OK, healthContext.Response.StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public async Task InvokeAsync_AlwaysAllowsLoopbackHealthCheckEvenWhenNotInAllowlist(string ipText)
    {
        var called = false;
        var middleware = CreateMiddleware(["203.0.113.0/24"], () => called = true);
        var context = CreateContext(IPAddress.Parse(ipText), "/health");

        await middleware.InvokeAsync(context);

        Assert.True(called);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_BlocksLoopbackToNonHealthPathsAndNonLoopbackToHealth()
    {
        var called = false;
        var middleware = CreateMiddleware(["203.0.113.0/24"], () => called = true);

        var loopbackHome = CreateContext(IPAddress.Loopback, "/");
        await middleware.InvokeAsync(loopbackHome);
        Assert.False(called);
        Assert.Equal(StatusCodes.Status403Forbidden, loopbackHome.Response.StatusCode);

        var externalHealth = CreateContext(IPAddress.Parse("198.51.100.10"), "/health");
        await middleware.InvokeAsync(externalHealth);
        Assert.False(called);
        Assert.Equal(StatusCodes.Status403Forbidden, externalHealth.Response.StatusCode);
    }

    private static ClientNetworkFilterMiddleware CreateMiddleware(string[] allowedNetworks, Action onNext)
    {
        using var services = new ServiceCollection()
            .AddSingleton(Options.Create(TestOptions.Access(o => o.AllowedNetworks = allowedNetworks)))
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<ClientNetworkFilterMiddleware>>(NullLogger<ClientNetworkFilterMiddleware>.Instance)
            .BuildServiceProvider();
        return MiddlewareTestHelpers.CreateMiddleware<ClientNetworkFilterMiddleware>(services, onNext);
    }

    private static DefaultHttpContext CreateContext(IPAddress remoteIp, string path = "/")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remoteIp;
        context.Request.Path = path;
        return context;
    }
}

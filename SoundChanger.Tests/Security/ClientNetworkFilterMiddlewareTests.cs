using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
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
        var middleware = new ClientNetworkFilterMiddleware(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            ["127.0.0.0/8", "::1/128", "192.168.1.0/24"],
            NullLogger<ClientNetworkFilterMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(ipText);

        await middleware.InvokeAsync(context);

        Assert.True(called);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_HandlesIpv4MappedIpv6Addresses()
    {
        var called = false;
        var middleware = new ClientNetworkFilterMiddleware(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            ["10.0.0.0/8"],
            NullLogger<ClientNetworkFilterMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.1.2.3").MapToIPv6();

        await middleware.InvokeAsync(context);

        Assert.True(called);
    }

    [Fact]
    public async Task InvokeAsync_RejectsNonMatchingIpWith403()
    {
        var called = false;
        var middleware = new ClientNetworkFilterMiddleware(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            ["127.0.0.0/8", "::1/128"],
            NullLogger<ClientNetworkFilterMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.55");

        await middleware.InvokeAsync(context);

        Assert.False(called);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_EmptyAllowlistBypassesFilter()
    {
        var called = false;
        var middleware = new ClientNetworkFilterMiddleware(
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            [],
            NullLogger<ClientNetworkFilterMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.10");

        await middleware.InvokeAsync(context);

        Assert.True(called);
    }
}

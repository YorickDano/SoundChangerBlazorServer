using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class WebSocketOriginMiddlewareTests
{
    [Theory]
    [InlineData("http", "localhost", 5000, "http://localhost:5000", true)]
    [InlineData("https", "example.com", null, "https://example.com", true)]
    [InlineData("https", "example.com", 443, "https://example.com", true)]
    [InlineData("https", "example.com", null, "https://evil.example", false)]
    [InlineData("https", "example.com", null, "http://example.com", false)]
    [InlineData("https", "example.com", null, "", false)]
    [InlineData("https", "example.com", null, "not-a-uri", false)]
    [InlineData("http", "app.example", null, "https://app.example", false)]
    public void IsAllowedWebSocketOrigin_EnforcesSameOrigin(
        string scheme,
        string host,
        int? port,
        string origin,
        bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = port.HasValue ? new HostString(host, port.Value) : new HostString(host);
        if (!string.IsNullOrEmpty(origin))
        {
            context.Request.Headers.Origin = origin;
        }

        var actual = WebSocketOriginMiddleware.IsAllowedWebSocketOrigin(
            context.Request,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("https://app.example", LogLevel.Warning, 1)]
    [InlineData("https://foreign.example", LogLevel.Debug, 2)]
    public async Task Rejections_WarnOnceForProxyMismatch_AndDebugForForeignOrigin(
        string origin, LogLevel level, int count)
    {
        var logger = new ListLogger<WebSocketOriginMiddleware>();
        var middleware = new WebSocketOriginMiddleware(_ => throw new InvalidOperationException(),
            Options.Create(new WebSocketOriginOptions()), logger);

        for (var i = 0; i < 2; i++)
        {
            var context = new DefaultHttpContext();
            var feature = Substitute.For<IHttpWebSocketFeature>();
            feature.IsWebSocketRequest.Returns(true);
            context.Features.Set(feature);
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("app.example");
            context.Request.Headers.Origin = origin;
            await middleware.InvokeAsync(context);
            Assert.Equal(403, context.Response.StatusCode);
        }

        Assert.Equal(count, logger.Entries.Count);
        Assert.All(logger.Entries, entry => Assert.Equal(level, entry.Level));
        if (level == LogLevel.Warning)
        {
            Assert.Contains("ReverseProxy:Enabled", logger.Entries[0].Message, StringComparison.Ordinal);
        }
    }
}

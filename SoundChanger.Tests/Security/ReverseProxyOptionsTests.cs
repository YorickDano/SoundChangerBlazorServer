using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class ReverseProxyOptionsTests
{
    [Fact]
    public void BuildForwardedHeadersOptions_WhenDisabled_ReturnsNull()
    {
        var options = new ReverseProxyOptions { Enabled = false };
        Assert.Null(options.BuildForwardedHeadersOptions());
    }

    [Fact]
    public void BuildForwardedHeadersOptions_EnabledWithEmptyProxiesAndNetworks_Throws()
    {
        var options = new ReverseProxyOptions
        {
            Enabled = true,
            KnownProxies = [],
            KnownNetworks = []
        };

        Assert.Throws<InvalidOperationException>(() => options.BuildForwardedHeadersOptions());
    }

    [Fact]
    public void BuildForwardedHeadersOptions_ValidProxyAndCidr_ConfiguresExplicitLists()
    {
        var options = new ReverseProxyOptions
        {
            Enabled = true,
            ForwardLimit = 2,
            KnownProxies = ["127.0.0.1"],
            KnownNetworks = ["172.16.0.0/12"]
        };

        var forwarded = options.BuildForwardedHeadersOptions("localhost;app.example.com");

        Assert.NotNull(forwarded);
        Assert.Equal(2, forwarded.ForwardLimit);
        Assert.True(forwarded.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedFor));
        Assert.True(forwarded.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedProto));
        Assert.True(forwarded.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedHost));
        Assert.Equal(["localhost", "app.example.com"], forwarded.AllowedHosts);
        Assert.Contains(IPAddress.Loopback, forwarded.KnownProxies);
        Assert.Single(forwarded.KnownIPNetworks);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*")]
    public void BuildForwardedHeadersOptions_WithoutExplicitAllowedHosts_DisablesXForwardedHost(string? allowedHosts)
    {
        var options = new ReverseProxyOptions
        {
            Enabled = true,
            KnownProxies = ["127.0.0.1"]
        };

        var forwarded = options.BuildForwardedHeadersOptions(allowedHosts);

        Assert.NotNull(forwarded);
        Assert.True(forwarded.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedFor));
        Assert.True(forwarded.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedProto));
        Assert.False(forwarded.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedHost));
        Assert.Empty(forwarded.AllowedHosts);
    }
}

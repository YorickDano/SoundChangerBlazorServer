using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace SoundChangerBlazorServer.Security;

public sealed class ReverseProxyOptions
{
    public const string SectionName = "ReverseProxy";

    public bool Enabled { get; set; }

    public int ForwardLimit { get; set; } = 1;

    public string[] KnownProxies { get; set; } = [];

    public string[] KnownNetworks { get; set; } = [];

    public ForwardedHeadersOptions? BuildForwardedHeadersOptions()
    {
        if (!Enabled)
        {
            return null;
        }

        var proxies = KnownProxies
            .Where(entry => !string.IsNullOrWhiteSpace(entry))
            .Select(entry => IPAddress.Parse(entry.Trim()))
            .ToList();

        var networks = KnownNetworks
            .Where(entry => !string.IsNullOrWhiteSpace(entry))
            .Select(entry => System.Net.IPNetwork.Parse(entry.Trim()))
            .ToList();

        if (proxies.Count == 0 && networks.Count == 0)
        {
            throw new InvalidOperationException(
                "ReverseProxy:Enabled is true, but neither ReverseProxy:KnownProxies nor ReverseProxy:KnownNetworks is configured.");
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor
                | ForwardedHeaders.XForwardedProto
                | ForwardedHeaders.XForwardedHost,
            ForwardLimit = Math.Max(1, ForwardLimit)
        };

        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        foreach (var proxy in proxies)
        {
            options.KnownProxies.Add(proxy);
        }

        foreach (var network in networks)
        {
            options.KnownIPNetworks.Add(network);
        }

        return options;
    }
}

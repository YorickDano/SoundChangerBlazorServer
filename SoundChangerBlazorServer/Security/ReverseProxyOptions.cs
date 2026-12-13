using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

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

        if (!TryParseEndpoints(out var proxies, out var networks, out var error))
        {
            throw new InvalidOperationException(error);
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

    internal bool TryParseEndpoints(
        out List<IPAddress> proxies,
        out List<System.Net.IPNetwork> networks,
        out string? error)
    {
        proxies = [];
        networks = [];
        error = null;

        foreach (var entry in KnownProxies ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            if (!IPAddress.TryParse(entry.Trim(), out var ip))
            {
                error = $"{SectionName}:{nameof(KnownProxies)} contains invalid IP '{entry}'.";
                return false;
            }

            proxies.Add(ip);
        }

        foreach (var entry in KnownNetworks ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            if (!System.Net.IPNetwork.TryParse(entry.Trim(), out var network))
            {
                error = $"{SectionName}:{nameof(KnownNetworks)} contains invalid CIDR '{entry}'.";
                return false;
            }

            networks.Add(network);
        }

        if (proxies.Count == 0 && networks.Count == 0)
        {
            error = "ReverseProxy:Enabled is true, but neither ReverseProxy:KnownProxies nor ReverseProxy:KnownNetworks is configured.";
            return false;
        }

        return true;
    }
}

public sealed class ReverseProxyOptionsValidator : IValidateOptions<ReverseProxyOptions>
{
    public ValidateOptionsResult Validate(string? name, ReverseProxyOptions options)
    {
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        if (options.ForwardLimit < 1)
        {
            return ValidateOptionsResult.Fail(
                $"{ReverseProxyOptions.SectionName}:{nameof(ReverseProxyOptions.ForwardLimit)} must be at least 1.");
        }

        return options.TryParseEndpoints(out _, out _, out var error)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(error!);
    }
}

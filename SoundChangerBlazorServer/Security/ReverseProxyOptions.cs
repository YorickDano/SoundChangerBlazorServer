using System.ComponentModel.DataAnnotations;
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace SoundChangerBlazorServer.Security;

public sealed class ReverseProxyOptions : IValidatableObject
{
    public const string SectionName = "ReverseProxy";

    public bool Enabled { get; set; }

    /// <summary>
    /// Defaults to true outside Development. When true and <see cref="Enabled"/> is false,
    /// anonymous guest requests carrying <c>X-Forwarded-For</c> are rejected with HTTP 403
    /// instead of only logging a warning.
    /// </summary>
    public bool? RejectUnconfiguredForwardedHeaders { get; set; }

    [Range(1, 16)]
    public int ForwardLimit { get; set; } = 1;

    public string[] KnownProxies { get; set; } = [];

    public string[] KnownNetworks { get; set; } = [];

    public ForwardedHeadersOptions? BuildForwardedHeadersOptions(string? allowedHostsConfig = null)
    {
        if (!Enabled)
        {
            return null;
        }

        if (!TryParseEndpoints(out var proxies, out var networks, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var allowedHosts = ParseAllowedHosts(allowedHostsConfig);
        var headers = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        if (allowedHosts.Count > 0)
        {
            headers |= ForwardedHeaders.XForwardedHost;
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = headers,
            ForwardLimit = Math.Max(1, ForwardLimit)
        };

        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        options.AllowedHosts.Clear();

        foreach (var host in allowedHosts)
        {
            options.AllowedHosts.Add(host);
        }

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

    internal static List<string> ParseAllowedHosts(string? allowedHostsConfig)
    {
        if (string.IsNullOrWhiteSpace(allowedHostsConfig))
        {
            return [];
        }

        var result = new List<string>();
        foreach (var raw in allowedHostsConfig.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw == "*")
            {
                // Wildcard AllowedHosts must never authorize arbitrary X-Forwarded-Host spoofing.
                return [];
            }

            result.Add(raw);
        }

        return result;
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

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (!TryParseEndpoints(out _, out _, out var error))
        {
            yield return new ValidationResult(error!, [nameof(KnownProxies), nameof(KnownNetworks)]);
        }
    }
}

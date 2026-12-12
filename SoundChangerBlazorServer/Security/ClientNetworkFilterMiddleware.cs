using System.Net;
using Microsoft.Extensions.Options;

namespace SoundChangerBlazorServer.Security;

public sealed class ClientNetworkFilterMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IReadOnlyList<IPNetwork> _allowedNetworks;
    private readonly ILogger<ClientNetworkFilterMiddleware> _logger;

    public ClientNetworkFilterMiddleware(
        RequestDelegate next,
        IOptions<AccessOptions> accessOptions,
        ILogger<ClientNetworkFilterMiddleware> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        ArgumentNullException.ThrowIfNull(accessOptions);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _allowedNetworks = accessOptions.Value.AllowedNetworks
            .Where(entry => !string.IsNullOrWhiteSpace(entry))
            .Select(entry => IPNetwork.Parse(entry.Trim()))
            .ToArray();
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (_allowedNetworks.Count == 0)
        {
            return _next(context);
        }

        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp is not null && IsAllowed(remoteIp))
        {
            return _next(context);
        }

        _logger.LogWarning(
            "Blocked request from {RemoteIp} outside configured Access:AllowedNetworks.",
            remoteIp?.ToString() ?? "<unknown>");

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    private bool IsAllowed(IPAddress remoteIp)
    {
        var normalized = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;

        foreach (var network in _allowedNetworks)
        {
            if (network.Contains(normalized)
                || (remoteIp.IsIPv4MappedToIPv6 && network.Contains(remoteIp)))
            {
                return true;
            }
        }

        return false;
    }
}

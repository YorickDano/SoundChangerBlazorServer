using Microsoft.Extensions.Options;

namespace SoundChangerBlazorServer.Security;

public sealed class WebSocketOriginMiddleware(
    RequestDelegate next,
    IOptions<WebSocketOriginOptions> options,
    ILogger<WebSocketOriginMiddleware> logger)
{
    private readonly HashSet<string> _allowedOrigins = options.Value.AllowedOrigins
        .Select(origin => NormalizeOrigin(origin)!)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    private int _mismatchLogged;

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!context.WebSockets.IsWebSocketRequest || IsAllowedWebSocketOrigin(request, _allowedOrigins))
        {
            return next(context);
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        if (Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
            && origin.Scheme is "http" or "https"
            && string.Equals(origin.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            if (Interlocked.Exchange(ref _mismatchLogged, 1) == 0)
            {
                logger.LogWarning(
                    "WebSocket Origin {Origin} does not match {Scheme}://{Host} (X-Forwarded-Proto present: {HasForwardedProto}). " +
                    "Behind a TLS proxy set ReverseProxy:Enabled and ReverseProxy:KnownProxies or WebSockets:AllowedOrigins. " +
                    "SignalR falls back to long polling.",
                    origin.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped),
                    request.Scheme, request.Host, request.Headers.ContainsKey("X-Forwarded-Proto"));
            }
        }
        else
        {
            logger.LogDebug("WebSocket request rejected due to missing, invalid or foreign Origin.");
        }

        return Task.CompletedTask;
    }

    internal static string? NormalizeOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)
            || !Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme is not ("http" or "https")))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    internal static bool IsAllowedWebSocketOrigin(
        HttpRequest request,
        IReadOnlySet<string> configuredOrigins)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(configuredOrigins);

        var originHeader = request.Headers.Origin.ToString();
        var normalizedOrigin = NormalizeOrigin(originHeader);
        if (normalizedOrigin is null
            || !Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out var originUri))
        {
            return false;
        }

        if (configuredOrigins.Contains(normalizedOrigin))
        {
            return true;
        }

        var requestPort = request.Host.Port ?? (request.IsHttps ? 443 : 80);
        return string.Equals(originUri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(originUri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)
            && originUri.Port == requestPort;
    }
}

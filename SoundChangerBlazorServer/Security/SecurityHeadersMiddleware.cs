namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Attaches browser security response headers (CSP, nosniff, Referrer-Policy,
/// X-Frame-Options, Permissions-Policy) to every HTTP response.
/// </summary>
public sealed class SecurityHeadersMiddleware
{
    public const string ContentSecurityPolicyValue =
        "default-src 'self'; " +
        "img-src 'self' https://*.ytimg.com https://*.ggpht.com https://*.googleusercontent.com data:; " +
        "media-src 'self' blob:; " +
        "connect-src 'self' ws: wss:; " +
        "script-src 'self'; " +
        "worker-src 'self'; " +
        "style-src 'self' 'unsafe-inline'; " +
        "frame-ancestors 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self' https://accounts.google.com";

    private readonly RequestDelegate _next;

    public SecurityHeadersMiddleware(RequestDelegate next)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
    }

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(static state =>
        {
            var headers = ((HttpContext)state).Response.Headers;

            headers.TryAdd("X-Content-Type-Options", "nosniff");
            headers.TryAdd("Referrer-Policy", "no-referrer");
            // Override Antiforgery's default SAMEORIGIN with DENY to match frame-ancestors 'none'.
            headers["X-Frame-Options"] = "DENY";
            headers.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=()");
            headers.TryAdd("Content-Security-Policy", ContentSecurityPolicyValue);

            return Task.CompletedTask;
        }, context);

        return _next(context);
    }
}

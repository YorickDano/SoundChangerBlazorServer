using Microsoft.Extensions.Options;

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
    private readonly SecurityHeadersOptions _options;

    public SecurityHeadersMiddleware(
        RequestDelegate next,
        IOptions<SecurityHeadersOptions>? options = null)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _options = options?.Value ?? new SecurityHeadersOptions();
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (!_options.Enabled)
        {
            return _next(context);
        }

        context.Response.OnStarting(static state =>
        {
            var (httpContext, options) = ((HttpContext, SecurityHeadersOptions))state;
            var headers = httpContext.Response.Headers;

            headers.TryAdd("X-Content-Type-Options", "nosniff");
            headers.TryAdd("Referrer-Policy", "no-referrer");
            // Override Antiforgery's default SAMEORIGIN with DENY to match frame-ancestors 'none'.
            headers["X-Frame-Options"] = "DENY";
            headers.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=()");

            var cspHeader = options.CspReportOnly
                ? "Content-Security-Policy-Report-Only"
                : "Content-Security-Policy";
            headers.TryAdd(cspHeader, ContentSecurityPolicyValue);

            return Task.CompletedTask;
        }, (context, _options));

        return _next(context);
    }
}

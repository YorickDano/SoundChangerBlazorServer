using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public sealed class WorkspaceIdentityMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ITimeLimitedDataProtector _protector;
    private readonly IUserWorkspaceManager _workspaceManager;
    private readonly WorkspaceOptions _workspaceOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WorkspaceIdentityMiddleware> _logger;
    private readonly bool _reverseProxyEnabled;
    private readonly bool _rejectUnconfiguredForwardedHeaders;
    private readonly bool _isDevelopment;
    private int _unforwardedProxyWarningLogged;

    public WorkspaceIdentityMiddleware(
        RequestDelegate next,
        IDataProtectionProvider dataProtectionProvider,
        IUserWorkspaceManager workspaceManager,
        IOptions<WorkspaceOptions> workspaceOptions,
        ILogger<WorkspaceIdentityMiddleware> logger,
        IOptions<ReverseProxyOptions> reverseProxyOptions,
        IHostEnvironment hostEnvironment,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        ArgumentNullException.ThrowIfNull(workspaceManager);
        ArgumentNullException.ThrowIfNull(workspaceOptions);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(reverseProxyOptions);
        ArgumentNullException.ThrowIfNull(hostEnvironment);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _next = next;
        _protector = dataProtectionProvider
            .CreateProtector(AuthConstants.GuestWorkspaceCookieProtectorPurpose)
            .ToTimeLimitedDataProtector();
        _workspaceManager = workspaceManager;
        _workspaceOptions = workspaceOptions.Value;
        _timeProvider = timeProvider;
        _logger = logger;
        _reverseProxyEnabled = reverseProxyOptions.Value.Enabled;
        _isDevelopment = hostEnvironment.IsDevelopment();
        _rejectUnconfiguredForwardedHeaders = reverseProxyOptions.Value.RejectUnconfiguredForwardedHeaders ?? !_isDevelopment;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var hasUnconfiguredForwardedHeader = CheckUnconfiguredProxyHeader(context);
        if (hasUnconfiguredForwardedHeader
            && _rejectUnconfiguredForwardedHeaders
            && !_isDevelopment
            && context.User.Identity?.IsAuthenticated != true
            && !IsAuthEndpoint(context.Request.Path))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync("Forwarded headers are not trusted by this server.", context.RequestAborted);
            return;
        }

        AttachClientIp(context);

        if (context.User.Identity?.IsAuthenticated == true)
        {
            var user = CurrentUserClaims.TryRead(context.User);
            if (user is not null)
            {
                MarkActiveIfPresent(user.WorkspaceKey);
            }
        }
        else
        {
            var guestKey = GuestWorkspaceCookie.TryReadKey(
                context,
                _protector,
                out var expirationUtc,
                _isDevelopment,
                _logger);
            if (guestKey is not null && _workspaceManager.IsGuestKeyRevoked(guestKey))
            {
                guestKey = null;
            }

            var cookiesUnavailable = false;
            // Logout owns cookie cleanup. Minting a guest cookie here could replace a
            // workspace cookie withheld by the browser on an invalid cross-site POST.
            var canSetCookie = !context.Response.HasStarted && !context.WebSockets.IsWebSocketRequest
                && !context.Request.Path.StartsWithSegments(AuthConstants.LogoutPath, StringComparison.OrdinalIgnoreCase);

            if (guestKey is null)
            {
                guestKey = WorkspaceKey.CreateGuest();

                if (context.Request.Path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase))
                {
                    cookiesUnavailable = true;
                }

                if (canSetCookie)
                {
                    GuestWorkspaceCookie.SetKey(
                        context,
                        _protector,
                        guestKey,
                        _workspaceOptions.CookieLifetime,
                        _isDevelopment);
                }
            }
            else if (canSetCookie
                     && expirationUtc - _timeProvider.GetUtcNow() < _workspaceOptions.CookieLifetime / 2)
            {
                GuestWorkspaceCookie.SetKey(
                    context,
                    _protector,
                    guestKey,
                    _workspaceOptions.CookieLifetime,
                    _isDevelopment);
            }

            AttachWorkspaceIdentity(context, guestKey, cookiesUnavailable);
            MarkActiveIfPresent(guestKey);
        }

        await _next(context).ConfigureAwait(false);
    }

    private static void AttachWorkspaceIdentity(
        HttpContext context,
        string workspaceKey,
        bool cookiesUnavailable)
    {
        if (context.User.HasClaim(c => c.Type == AuthConstants.WorkspaceKeyClaim))
        {
            return;
        }

        var claims = new List<Claim>(2)
        {
            new(AuthConstants.WorkspaceKeyClaim, workspaceKey)
        };

        if (cookiesUnavailable)
        {
            claims.Add(new Claim(AuthConstants.CookiesUnavailableClaim, "true"));
        }

        // Passing no authenticationType keeps IsAuthenticated == false for guests
        // while still flowing workspace claims into Blazor's ServerAuthenticationStateProvider.
        context.User.AddIdentity(new ClaimsIdentity(claims));
    }

    /// <summary>
    /// Guests are rate limited per client IP. Behind a reverse proxy that is not
    /// configured as trusted, every guest appears with the proxy's address and
    /// shares one budget, so tell the operator once instead of failing silently.
    /// </summary>
    private bool CheckUnconfiguredProxyHeader(HttpContext context)
    {
        if (_reverseProxyEnabled
            || _isDevelopment
            || !context.Request.Headers.ContainsKey("X-Forwarded-For"))
        {
            return false;
        }

        if (Interlocked.Exchange(ref _unforwardedProxyWarningLogged, 1) == 0)
        {
            _logger.LogWarning(
                "Requests include X-Forwarded-For but ReverseProxy:Enabled is false. All guests behind the proxy share its address ({RemoteIp}) for rate limiting; configure ReverseProxy:KnownProxies/KnownNetworks.",
                context.Connection.RemoteIpAddress?.ToString() ?? "<unknown>");
        }

        return true;
    }

    private static bool IsAuthEndpoint(PathString path) =>
        path.StartsWithSegments("/auth", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/signin-google", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Flows the caller's network address into the circuit's claims so
    /// interactive actions can be rate limited per client. The claim lives in a
    /// request-only identity and is never written into the auth cookie.
    /// </summary>
    private static void AttachClientIp(HttpContext context)
    {
        if (context.User.HasClaim(c => c.Type == AuthConstants.ClientIpClaim))
        {
            return;
        }

        var clientIp = NormalizeClientIp(context.Connection.RemoteIpAddress);
        if (clientIp is not null)
        {
            context.User.AddIdentity(new ClaimsIdentity([new Claim(AuthConstants.ClientIpClaim, clientIp)]));
        }
    }

    /// <summary>
    /// IPv4 is used as-is. IPv6 uses /56 for rate limiting and ClientNetwork additionally groups guests by /48.
    /// </summary>
    public static string? NormalizeClientIp(IPAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        bytes[7..].Clear();
        return new IPAddress(bytes) + "/56";
    }

    private void MarkActiveIfPresent(string workspaceKey)
    {
        if (_workspaceManager.TryGet(workspaceKey, out var workspace))
        {
            workspace?.MarkActive();
        }
    }
}

using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public static class GuestWorkspaceCookie
{
    public static string? TryReadKey(
        HttpContext httpContext,
        ITimeLimitedDataProtector protector,
        bool isDevelopment = false,
        ILogger? logger = null) =>
        TryReadKey(httpContext, protector, out _, isDevelopment, logger);

    public static string? TryReadKey(
        HttpContext httpContext,
        ITimeLimitedDataProtector protector,
        out DateTimeOffset expirationUtc,
        bool isDevelopment = false,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(protector);

        expirationUtc = default;
        var cookieName = AuthConstants.GetGuestWorkspaceCookieName(isDevelopment);
        if (!httpContext.Request.Cookies.TryGetValue(cookieName, out var rawCookie)
            || string.IsNullOrWhiteSpace(rawCookie))
        {
            return null;
        }

        try
        {
            var unprotected = protector.Unprotect(rawCookie, out expirationUtc);
            return WorkspaceKey.IsValid(unprotected) && WorkspaceKey.IsGuest(unprotected)
                ? unprotected
                : null;
        }
        catch (CryptographicException ex)
        {
            logger?.LogDebug(ex, "Ignoring invalid or expired guest workspace cookie.");
            expirationUtc = default;
            return null;
        }
    }

    public static void SetKey(
        HttpContext httpContext,
        ITimeLimitedDataProtector protector,
        string guestKey,
        TimeSpan lifetime,
        bool isDevelopment = false)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentException.ThrowIfNullOrWhiteSpace(guestKey);

        var protectedKey = protector.Protect(guestKey, lifetime);
        httpContext.Response.Cookies.Append(
            AuthConstants.GetGuestWorkspaceCookieName(isDevelopment),
            protectedKey,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = !isDevelopment || httpContext.Request.IsHttps,
                IsEssential = true,
                MaxAge = lifetime,
                Path = "/"
            });
    }

    public static void Delete(HttpContext httpContext, bool isDevelopment = false)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        httpContext.Response.Cookies.Delete(
            AuthConstants.GetGuestWorkspaceCookieName(isDevelopment),
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = !isDevelopment || httpContext.Request.IsHttps,
                Path = "/"
            });
    }
}

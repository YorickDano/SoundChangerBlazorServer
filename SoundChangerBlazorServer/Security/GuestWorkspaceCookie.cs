using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public static class GuestWorkspaceCookie
{
    public static string? TryReadKey(
        HttpContext httpContext,
        IDataProtector protector,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(protector);

        if (!httpContext.Request.Cookies.TryGetValue(AuthConstants.GuestWorkspaceCookieName, out var rawCookie)
            || string.IsNullOrWhiteSpace(rawCookie))
        {
            return null;
        }

        try
        {
            var unprotected = protector.Unprotect(rawCookie);
            return WorkspaceKey.IsValid(unprotected) && WorkspaceKey.IsGuest(unprotected)
                ? unprotected
                : null;
        }
        catch (CryptographicException ex)
        {
            logger?.LogDebug(ex, "Ignoring invalid or expired guest workspace cookie.");
            return null;
        }
    }

    public static void SetKey(
        HttpContext httpContext,
        IDataProtector protector,
        string guestKey,
        TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentException.ThrowIfNullOrWhiteSpace(guestKey);

        var protectedKey = protector.Protect(guestKey);
        httpContext.Response.Cookies.Append(
            AuthConstants.GuestWorkspaceCookieName,
            protectedKey,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = httpContext.Request.IsHttps,
                IsEssential = true,
                MaxAge = lifetime,
                Path = "/"
            });
    }

    public static void Delete(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        httpContext.Response.Cookies.Delete(
            AuthConstants.GuestWorkspaceCookieName,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = httpContext.Request.IsHttps,
                Path = "/"
            });
    }
}

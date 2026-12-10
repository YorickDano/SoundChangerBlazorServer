using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public static class WorkspaceCookieHelper
{
    public static string? TryReadGuestKey(
        HttpContext httpContext,
        IDataProtector protector,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(protector);

        if (!httpContext.Request.Cookies.TryGetValue(WorkspaceClaims.WorkspaceCookieName, out var rawCookie)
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

    public static void AppendGuestCookie(
        HttpContext httpContext,
        IDataProtector protector,
        string guestKey,
        TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(protector);

        var protectedKey = protector.Protect(guestKey);
        httpContext.Response.Cookies.Append(
            WorkspaceClaims.WorkspaceCookieName,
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

    public static void DeleteGuestCookie(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        httpContext.Response.Cookies.Delete(
            WorkspaceClaims.WorkspaceCookieName,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = httpContext.Request.IsHttps,
                Path = "/"
            });
    }

    public static async Task<bool> ValidateAntiforgeryAsync(
        HttpContext httpContext,
        IAntiforgery antiforgery)
    {
        try
        {
            await antiforgery.ValidateRequestAsync(httpContext).ConfigureAwait(false);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }
}

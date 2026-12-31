using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using SoundChanger.Core.Tenancy;
using SoundChanger.Infrastructure.Persistence;
using SoundChangerBlazorServer.Security;

namespace SoundChangerBlazorServer.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/auth/google/login", async (
            string? returnUrl,
            HttpContext httpContext,
            IAuthenticationSchemeProvider schemeProvider,
            IDataProtectionProvider dataProtectionProvider,
            IUserWorkspaceManager workspaceManager,
            IHostEnvironment environment) =>
        {
            var safeReturnUrl = NormalizeLocalReturnUrl(returnUrl);
            if (await schemeProvider.GetSchemeAsync(GoogleDefaults.AuthenticationScheme) is null)
            {
                return Results.Redirect($"/auth/error?reason={AuthConstants.UnconfiguredErrorReason}");
            }

            var properties = new AuthenticationProperties
            {
                RedirectUri = safeReturnUrl
            };

            var guestWorkspaceKey = TryGetCurrentGuestWorkspaceKey(
                httpContext,
                dataProtectionProvider,
                workspaceManager,
                environment.IsDevelopment());
            if (!string.IsNullOrEmpty(guestWorkspaceKey))
            {
                properties.Items[GoogleAuthEvents.GuestWorkspaceItemKey] = guestWorkspaceKey;
            }

            return Results.Challenge(properties, [GoogleDefaults.AuthenticationScheme]);
        }).AllowAnonymous();

        endpoints.MapPost("/auth/logout", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            ISessionCutoffStore sessionCutoffStore,
            TimeProvider timeProvider,
            IHostEnvironment environment) =>
        {
            if (!await antiforgery.TryValidateRequestAsync(httpContext).ConfigureAwait(false))
            {
                return Results.BadRequest();
            }

            if (CurrentUserClaims.TryRead(httpContext.User) is { IsAuthenticated: true, UserId: { } userId })
            {
                await sessionCutoffStore.RevokeAllAsync(
                    userId,
                    timeProvider.GetUtcNow(),
                    httpContext.RequestAborted).ConfigureAwait(false);
            }

            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                .ConfigureAwait(false);

            GuestWorkspaceCookie.Delete(httpContext, environment.IsDevelopment());
            httpContext.Response.Headers["Clear-Site-Data"] = "\"cache\"";
            return Results.Redirect("/");
        }).AllowAnonymous();

        return endpoints;
    }

    public static string NormalizeLocalReturnUrl(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl)
        && returnUrl[0] == '/'
        && RedirectHttpResult.IsLocalUrl(returnUrl)
            ? returnUrl
            : "/";

    private static string? TryGetCurrentGuestWorkspaceKey(
        HttpContext httpContext,
        IDataProtectionProvider dataProtectionProvider,
        IUserWorkspaceManager workspaceManager,
        bool isDevelopment)
    {
        var user = CurrentUserClaims.TryRead(httpContext.User);
        if (user is { IsAuthenticated: true })
        {
            return null;
        }

        if (user is not null && WorkspaceKey.IsGuest(user.WorkspaceKey))
        {
            return workspaceManager.IsGuestKeyRevoked(user.WorkspaceKey) ? null : user.WorkspaceKey;
        }

        var protector = dataProtectionProvider
            .CreateProtector(AuthConstants.GuestWorkspaceCookieProtectorPurpose)
            .ToTimeLimitedDataProtector();
        var key = GuestWorkspaceCookie.TryReadKey(httpContext, protector, isDevelopment);
        return key is not null && !workspaceManager.IsGuestKeyRevoked(key) ? key : null;
    }
}

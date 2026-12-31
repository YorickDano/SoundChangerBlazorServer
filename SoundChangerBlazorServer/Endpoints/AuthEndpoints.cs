using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.Persistence;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Utils;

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

        endpoints.MapPost(AuthConstants.LogoutPath, async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            ISessionCutoffStore sessionCutoffStore,
            TimeProvider timeProvider,
            ILoggerFactory loggerFactory,
            IHostEnvironment environment) =>
        {
            if (!await antiforgery.TryValidateRequestAsync(httpContext).ConfigureAwait(false))
            {
                if (httpContext.User.Identities.Any(identity => identity.IsAuthenticated))
                {
                    return Results.BadRequest();
                }

                // Only finish local cleanup for a cookie rejected by the server on this request.
                // A plain anonymous POST must not discard a guest workspace or expire a withheld auth cookie.
                if (!httpContext.Items.ContainsKey(AuthCookieEvents.RejectedSessionItemKey))
                {
                    return Results.Redirect("/");
                }
            }

            var redirect = "/";
            if (CurrentUserClaims.TryRead(httpContext.User) is { IsAuthenticated: true, UserId: { } userId })
            {
                try
                {
                    await sessionCutoffStore.RevokeAllAsync(
                        userId,
                        timeProvider.GetUtcNow(),
                        httpContext.RequestAborted).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    var correlationId = UiErrorFormatting.CreateCorrelationId();
                    loggerFactory.CreateLogger(typeof(AuthEndpoints)).LogError(
                        "Could not revoke other sessions for {UserSummary} ({ErrorType}, ref: {CorrelationId}).",
                        LogRedaction.Summarize(userId), ex.GetType().Name, correlationId);
                    redirect = $"/auth/error?reason={AuthConstants.LocalLogoutOnlyReason}&ref={correlationId}";
                }
            }

            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                .ConfigureAwait(false);

            GuestWorkspaceCookie.Delete(httpContext, environment.IsDevelopment());
            httpContext.Response.Headers["Clear-Site-Data"] = "\"cache\"";
            return Results.Redirect(redirect);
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

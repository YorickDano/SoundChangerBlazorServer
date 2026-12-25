using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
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
            IHostEnvironment environment,
            IOptions<AccessOptions> accessOptions) =>
        {
            var safeReturnUrl = NormalizeLocalReturnUrl(returnUrl);
            var scheme = await schemeProvider.GetSchemeAsync(GoogleDefaults.AuthenticationScheme)
                ?? await schemeProvider.GetDefaultChallengeSchemeAsync();

            if (scheme is null
                || string.Equals(scheme.Name, CookieAuthenticationDefaults.AuthenticationScheme, StringComparison.Ordinal))
            {
                return Results.Redirect(accessOptions.Value.RequireSignIn
                    ? "/auth/error?reason=unconfigured"
                    : "/?auth=unconfigured");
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
                properties.Items[GoogleSignInHandler.GuestWorkspaceItemKey] = guestWorkspaceKey;
            }

            return Results.Challenge(properties, [scheme.Name]);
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

        endpoints.MapGet("/auth/denied", () =>
            Results.Content(
                RenderAuthStatusPage(
                    title: "Access restricted · SoundChanger",
                    heading: "Access restricted",
                    message: "This Google account is not on the allowed list for this SoundChanger instance.",
                    actionHref: "/",
                    actionText: "Return to SoundChanger"),
                "text/html; charset=utf-8",
                statusCode: StatusCodes.Status403Forbidden))
            .AllowAnonymous();

        endpoints.MapGet("/auth/error", (string? reason, IHostEnvironment environment) =>
        {
            var isUnconfigured = string.Equals(reason, "unconfigured", StringComparison.OrdinalIgnoreCase);
            if (isUnconfigured)
            {
                var detail = environment.IsDevelopment()
                    ? "Configure Google:ClientId and Google:ClientSecret on this server (or disable Access:RequireSignIn) to continue."
                    : "Sign-in is not configured on this server. Please contact the administrator.";

                return Results.Content(
                    RenderAuthStatusPage(
                        title: "Sign-in not configured · SoundChanger",
                        heading: "Google sign-in is not configured",
                        message: detail),
                    "text/html; charset=utf-8",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return Results.Content(
                RenderAuthStatusPage(
                    title: "Sign-in failed · SoundChanger",
                    heading: "Sign-in failed",
                    message: "Could not complete Google sign-in. Please try again.",
                    actionHref: "/auth/google/login",
                    actionText: "Try again"),
                "text/html; charset=utf-8",
                statusCode: StatusCodes.Status401Unauthorized);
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

    private static string RenderAuthStatusPage(
        string title,
        string heading,
        string message,
        string? actionHref = null,
        string? actionText = null)
    {
        var actionMarkup = !string.IsNullOrWhiteSpace(actionHref) && !string.IsNullOrWhiteSpace(actionText)
            ? $"\n                    <a class=\"btn btn-primary\" href=\"{WebUtility.HtmlEncode(actionHref)}\">{WebUtility.HtmlEncode(actionText)}</a>"
            : string.Empty;

        return $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                <title>{{WebUtility.HtmlEncode(title)}}</title>
                <link rel="stylesheet" href="/css/main.css" />
            </head>
            <body>
                <main class="app-main" style="max-width: 560px; margin: 4rem auto; padding: 0 1.5rem;">
                    <section class="panel empty-state">
                        <h1>{{WebUtility.HtmlEncode(heading)}}</h1>
                        <p>{{WebUtility.HtmlEncode(message)}}</p>{{actionMarkup}}
                    </section>
                </main>
            </body>
            </html>
            """;
    }
}

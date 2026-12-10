using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Tenancy;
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

            var guestWorkspaceKey = TryGetCurrentGuestWorkspaceKey(httpContext, dataProtectionProvider);
            if (!string.IsNullOrEmpty(guestWorkspaceKey))
            {
                properties.Items[GoogleSignInHandler.GuestWorkspaceItemKey] = guestWorkspaceKey;
            }

            return Results.Challenge(properties, [scheme.Name]);
        }).AllowAnonymous();

        endpoints.MapPost("/auth/logout", async (
            HttpContext httpContext,
            IAntiforgery antiforgery) =>
        {
            if (!await WorkspaceCookieHelper.ValidateAntiforgeryAsync(httpContext, antiforgery).ConfigureAwait(false))
            {
                return Results.BadRequest();
            }

            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                .ConfigureAwait(false);

            WorkspaceCookieHelper.DeleteGuestCookie(httpContext);
            return Results.Redirect("/");
        }).AllowAnonymous();

        endpoints.MapGet("/auth/denied", (HttpContext httpContext) =>
        {
            httpContext.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Results.Content(DeniedPageHtml, "text/html; charset=utf-8");
        }).AllowAnonymous();

        endpoints.MapGet("/auth/error", (string? reason, HttpContext httpContext) =>
        {
            var isUnconfigured = string.Equals(reason, "unconfigured", StringComparison.OrdinalIgnoreCase);
            httpContext.Response.StatusCode = isUnconfigured
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status401Unauthorized;
            return Results.Content(
                isUnconfigured ? UnconfiguredPageHtml : FailedAuthPageHtml,
                "text/html; charset=utf-8");
        }).AllowAnonymous();

        return endpoints;
    }

    public static string NormalizeLocalReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return "/";
        }

        var trimmed = returnUrl.Trim();
        if (trimmed.Length == 1 && trimmed[0] == '/')
        {
            return "/";
        }

        if (trimmed[0] == '/'
            && trimmed[1] != '/'
            && trimmed[1] != '\\'
            && !trimmed.Contains('\r')
            && !trimmed.Contains('\n'))
        {
            return trimmed;
        }

        return "/";
    }

    private static string? TryGetCurrentGuestWorkspaceKey(
        HttpContext httpContext,
        IDataProtectionProvider dataProtectionProvider)
    {
        var snapshot = UserContextClaimsReader.TryFromPrincipal(httpContext.User);
        if (snapshot is not null && !snapshot.IsAuthenticated && WorkspaceKey.IsGuest(snapshot.WorkspaceKey))
        {
            return snapshot.WorkspaceKey;
        }

        var protector = dataProtectionProvider.CreateProtector(WorkspaceClaims.WorkspaceCookieProtectorPurpose);
        return WorkspaceCookieHelper.TryReadGuestKey(httpContext, protector);
    }

    private const string DeniedPageHtml = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <title>Access restricted · SoundChanger</title>
            <link rel="stylesheet" href="/css/main.css" />
        </head>
        <body>
            <main class="app-main" style="max-width: 560px; margin: 4rem auto; padding: 0 1.5rem;">
                <section class="panel empty-state">
                    <h1>Access restricted</h1>
                    <p>This Google account is not on the allowed list for this SoundChanger instance.</p>
                    <a class="btn btn-primary" href="/">Return to SoundChanger</a>
                </section>
            </main>
        </body>
        </html>
        """;

    private const string UnconfiguredPageHtml = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <title>Sign-in not configured · SoundChanger</title>
            <link rel="stylesheet" href="/css/main.css" />
        </head>
        <body>
            <main class="app-main" style="max-width: 560px; margin: 4rem auto; padding: 0 1.5rem;">
                <section class="panel empty-state">
                    <h1>Google sign-in is not configured</h1>
                    <p>Configure Google:ClientId and Google:ClientSecret on this server (or disable Access:RequireSignIn) to continue.</p>
                </section>
            </main>
        </body>
        </html>
        """;

    private const string FailedAuthPageHtml = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <title>Sign-in failed · SoundChanger</title>
            <link rel="stylesheet" href="/css/main.css" />
        </head>
        <body>
            <main class="app-main" style="max-width: 560px; margin: 4rem auto; padding: 0 1.5rem;">
                <section class="panel empty-state">
                    <h1>Sign-in failed</h1>
                    <p>Could not complete Google sign-in. Please try again.</p>
                    <a class="btn btn-primary" href="/auth/google/login">Try again</a>
                </section>
            </main>
        </body>
        </html>
        """;
}

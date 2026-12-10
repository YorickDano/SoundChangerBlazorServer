using Microsoft.AspNetCore.Antiforgery;
using SoundChanger.Core.OAuth;
using SoundChangerBlazorServer.Security;

namespace SoundChangerBlazorServer.Endpoints;

public static class OAuthEndpoints
{
    public static IEndpointRouteBuilder MapYoutubeOAuthEndpoints(
        this IEndpointRouteBuilder endpoints,
        bool requireSignIn)
    {
        var connectRoute = endpoints.MapGet("/auth/youtube/connect", async (
            HttpContext httpContext,
            OAuthCallbackHandler handler,
            CancellationToken cancellationToken) =>
        {
            var user = UserContextClaimsReader.TryFromPrincipal(httpContext.User);
            if (user is null || !user.IsAuthenticated || string.IsNullOrWhiteSpace(user.UserId))
            {
                var loginUrl = "/auth/google/login?returnUrl=" + Uri.EscapeDataString("/auth/youtube/connect");
                return Results.Redirect(loginUrl);
            }

            OAuthConnectResult challenge;
            try
            {
                challenge = await handler
                    .CreateConnectChallengeAsync(user.UserId, user.Email, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                return Results.Redirect(OAuthCallbackFeedback.BuildRedirect(
                    OAuthCallbackFeedback.StatusFailed,
                    OAuthCallbackFeedback.ReasonConfig));
            }

            httpContext.Response.Cookies.Append(
                WorkspaceClaims.YoutubeOAuthCookieName,
                challenge.ProtectedTicket,
                new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    Secure = httpContext.Request.IsHttps,
                    IsEssential = true,
                    MaxAge = challenge.TicketLifetime,
                    Path = "/oauthcallback"
                });

            return Results.Redirect(challenge.AuthorizationUrl);
        });

        var callbackRoute = endpoints.MapGet("/oauthcallback", async (
            string? code,
            string? state,
            string? error,
            HttpContext httpContext,
            OAuthCallbackHandler handler,
            CancellationToken cancellationToken) =>
        {
            httpContext.Request.Cookies.TryGetValue(
                WorkspaceClaims.YoutubeOAuthCookieName,
                out var protectedCookie);

            // Always delete the one-time flow cookie immediately to prevent replay.
            httpContext.Response.Cookies.Delete(
                WorkspaceClaims.YoutubeOAuthCookieName,
                new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    Secure = httpContext.Request.IsHttps,
                    Path = "/oauthcallback"
                });

            var user = UserContextClaimsReader.TryFromPrincipal(httpContext.User);
            var currentUserId = user is { IsAuthenticated: true } ? user.UserId : null;

            var redirectUrl = await handler.HandleCallbackAsync(
                new OAuthCallbackRequest(currentUserId, protectedCookie, code, state, error),
                cancellationToken).ConfigureAwait(false);

            return Results.Redirect(redirectUrl);
        });

        var disconnectRoute = endpoints.MapPost("/auth/youtube/disconnect", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            OAuthCallbackHandler handler,
            CancellationToken cancellationToken) =>
        {
            if (!await WorkspaceCookieHelper.ValidateAntiforgeryAsync(httpContext, antiforgery).ConfigureAwait(false))
            {
                return Results.BadRequest();
            }

            var user = UserContextClaimsReader.TryFromPrincipal(httpContext.User);
            if (user is null || !user.IsAuthenticated || string.IsNullOrWhiteSpace(user.UserId))
            {
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }

            await handler.DisconnectAsync(user.UserId, cancellationToken).ConfigureAwait(false);
            return Results.Redirect(OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusDisconnected));
        }).RequireAuthorization(WorkspaceClaims.AppAccessPolicyName);

        if (requireSignIn)
        {
            connectRoute.RequireAuthorization(WorkspaceClaims.AppAccessPolicyName);
            callbackRoute.RequireAuthorization(WorkspaceClaims.AppAccessPolicyName);
        }

        return endpoints;
    }
}

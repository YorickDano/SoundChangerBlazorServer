using Microsoft.AspNetCore.Antiforgery;
using SoundChanger.Core.OAuth;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChangerBlazorServer.Endpoints;

public static class YoutubeOAuthEndpoints
{
    private const string CallbackPath = "/oauthcallback";

    public static IEndpointRouteBuilder MapYoutubeOAuthEndpoints(
        this IEndpointRouteBuilder endpoints,
        bool requireSignIn)
    {
        var connectRoute = endpoints.MapGet("/auth/youtube/connect", async (
            HttpContext httpContext,
            YoutubeOAuthFlowService flowService,
            CancellationToken cancellationToken) =>
        {
            var user = CurrentUserClaims.TryRead(httpContext.User);
            if (user is null || !user.IsAuthenticated || string.IsNullOrWhiteSpace(user.UserId))
            {
                var loginUrl = "/auth/google/login?returnUrl=" + Uri.EscapeDataString("/auth/youtube/connect");
                return Results.Redirect(loginUrl);
            }

            var callbackUri = BuildCallbackUri(httpContext.Request);
            YoutubeOAuthChallenge challenge;
            try
            {
                challenge = await flowService
                    .CreateConnectChallengeAsync(user.UserId, user.Email, callbackUri, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                return Results.Redirect(OAuthCallbackFeedback.BuildRedirect(
                    OAuthCallbackFeedback.StatusFailed,
                    OAuthCallbackFeedback.ReasonConfig));
            }

            httpContext.Response.Cookies.Append(
                AuthConstants.YoutubeOAuthCookieName,
                challenge.ProtectedTicket,
                CreateFlowCookieOptions(httpContext, challenge.TicketLifetime));

            return Results.Redirect(challenge.AuthorizationUrl);
        });

        var callbackRoute = endpoints.MapGet(CallbackPath, async (
            string? code,
            string? state,
            string? error,
            HttpContext httpContext,
            YoutubeOAuthFlowService flowService,
            CancellationToken cancellationToken) =>
        {
            httpContext.Request.Cookies.TryGetValue(
                AuthConstants.YoutubeOAuthCookieName,
                out var protectedCookie);

            // Always delete the one-time flow cookie immediately to prevent replay.
            httpContext.Response.Cookies.Delete(
                AuthConstants.YoutubeOAuthCookieName,
                CreateFlowCookieOptions(httpContext));

            var user = CurrentUserClaims.TryRead(httpContext.User);
            var currentUserId = user is { IsAuthenticated: true } ? user.UserId : null;

            var redirectUrl = await flowService.HandleCallbackAsync(
                new YoutubeOAuthCallbackRequest(
                    currentUserId,
                    protectedCookie,
                    code,
                    state,
                    error,
                    BuildCallbackUri(httpContext.Request)),
                cancellationToken).ConfigureAwait(false);

            return Results.Redirect(redirectUrl);
        });

        var disconnectRoute = endpoints.MapPost("/auth/youtube/disconnect", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            YoutubeOAuthFlowService flowService,
            CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.TryValidateRequestAsync(httpContext).ConfigureAwait(false))
            {
                return Results.BadRequest();
            }

            var user = CurrentUserClaims.TryRead(httpContext.User);
            if (user is null || !user.IsAuthenticated || string.IsNullOrWhiteSpace(user.UserId))
            {
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }

            await flowService.DisconnectAsync(user.UserId, cancellationToken).ConfigureAwait(false);
            return Results.Redirect(OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusDisconnected));
        }).RequireAuthorization(AuthConstants.AppAccessPolicyName);

        if (requireSignIn)
        {
            connectRoute.RequireAuthorization(AuthConstants.AppAccessPolicyName);
            callbackRoute.RequireAuthorization(AuthConstants.AppAccessPolicyName);
        }

        return endpoints;
    }

    private static string BuildCallbackUri(HttpRequest request) =>
        $"{request.Scheme}://{request.Host}{request.PathBase}{CallbackPath}";

    private static CookieOptions CreateFlowCookieOptions(HttpContext httpContext, TimeSpan? maxAge = null) =>
        new()
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = httpContext.Request.IsHttps,
            IsEssential = true,
            MaxAge = maxAge,
            Path = CallbackPath
        };
}

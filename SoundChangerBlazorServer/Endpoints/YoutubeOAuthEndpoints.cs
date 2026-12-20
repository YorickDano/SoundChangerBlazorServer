using Microsoft.AspNetCore.Antiforgery;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChangerBlazorServer.Endpoints;

public static class YoutubeOAuthEndpoints
{
    private const string CallbackPath = "/oauthcallback";

    public static IEndpointRouteBuilder MapYoutubeOAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/auth/youtube/connect", async (
            HttpContext httpContext,
            YoutubeOAuthFlowService flowService,
            IHostEnvironment environment,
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

            var isDevelopment = environment.IsDevelopment();
            httpContext.Response.Cookies.Append(
                AuthConstants.GetYoutubeOAuthCookieName(isDevelopment),
                challenge.ProtectedTicket,
                CreateFlowCookieOptions(httpContext, isDevelopment, challenge.TicketLifetime));

            return Results.Redirect(challenge.AuthorizationUrl);
        });

        endpoints.MapGet(CallbackPath, async (
            string? code,
            string? state,
            string? error,
            HttpContext httpContext,
            YoutubeOAuthFlowService flowService,
            IHostEnvironment environment,
            CancellationToken cancellationToken) =>
        {
            var isDevelopment = environment.IsDevelopment();
            var cookieName = AuthConstants.GetYoutubeOAuthCookieName(isDevelopment);
            httpContext.Request.Cookies.TryGetValue(cookieName, out var protectedCookie);

            // Always delete the one-time flow cookie immediately to prevent replay.
            httpContext.Response.Cookies.Delete(
                cookieName,
                CreateFlowCookieOptions(httpContext, isDevelopment));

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

        endpoints.MapPost("/auth/youtube/disconnect", async (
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
            if (!string.IsNullOrWhiteSpace(user?.UserId))
            {
                await flowService.DisconnectAsync(user.UserId, cancellationToken).ConfigureAwait(false);
            }

            return Results.Redirect(OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusDisconnected));
        }).RequireAuthorization(AuthConstants.AppAccessPolicyName);

        return endpoints;
    }

    private static string BuildCallbackUri(HttpRequest request) =>
        $"{request.Scheme}://{request.Host}{request.PathBase}{CallbackPath}";

    private static CookieOptions CreateFlowCookieOptions(
        HttpContext httpContext,
        bool isDevelopment,
        TimeSpan? maxAge = null) =>
        new()
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = !isDevelopment || httpContext.Request.IsHttps,
            IsEssential = true,
            MaxAge = maxAge,
            Path = CallbackPath
        };
}

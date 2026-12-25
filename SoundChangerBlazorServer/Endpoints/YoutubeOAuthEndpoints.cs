using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using SoundChanger.Infrastructure.OAuth;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChangerBlazorServer.Endpoints;

public static class YoutubeOAuthEndpoints
{
    public static IEndpointRouteBuilder MapYoutubeOAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/auth/youtube/connect", () => Results.Redirect("/youtubemusic"))
            .AllowAnonymous();

        endpoints.MapPost("/auth/youtube/connect", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            IOAuthTokenStore tokenStore,
            IAuthenticationSchemeProvider schemes,
            CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.TryValidateRequestAsync(httpContext).ConfigureAwait(false))
            {
                return Results.BadRequest();
            }

            var user = CurrentUserClaims.TryRead(httpContext.User);
            if (user is not { IsAuthenticated: true } || string.IsNullOrWhiteSpace(user.UserId))
            {
                var loginUrl = "/auth/google/login?returnUrl=" + Uri.EscapeDataString("/youtubemusic");
                return Results.Redirect(loginUrl);
            }

            if (await schemes.GetSchemeAsync(AuthConstants.YoutubeConsentScheme).ConfigureAwait(false) is null)
            {
                return Results.Redirect(OAuthCallbackFeedback.BuildRedirect(
                    OAuthCallbackFeedback.StatusFailed,
                    OAuthCallbackFeedback.ReasonConfig));
            }

            var existing = await tokenStore.GetTokensAsync(user.UserId, cancellationToken).ConfigureAwait(false);
            var properties = new GoogleChallengeProperties
            {
                RedirectUri = OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusOk),
                AccessType = "offline",
                IncludeGrantedScopes = true,
                LoginHint = user.Email,
                // Google only returns a refresh_token when consent is prompted explicitly.
                Prompt = string.IsNullOrWhiteSpace(existing?.RefreshToken) ? "consent" : null
            };
            properties.Items[AuthConstants.YoutubeConsentUserIdItem] = user.UserId;

            return Results.Challenge(properties, [AuthConstants.YoutubeConsentScheme]);
        });

        endpoints.MapPost("/auth/youtube/disconnect", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            YoutubeConnectionService connectionService,
            CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.TryValidateRequestAsync(httpContext).ConfigureAwait(false))
            {
                return Results.BadRequest();
            }

            var user = CurrentUserClaims.TryRead(httpContext.User);
            if (!string.IsNullOrWhiteSpace(user?.UserId))
            {
                await connectionService.DisconnectAsync(user.UserId, cancellationToken).ConfigureAwait(false);
            }

            return Results.Redirect(OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusDisconnected));
        }).RequireAuthorization(AuthConstants.AppAccessPolicyName);

        return endpoints;
    }
}

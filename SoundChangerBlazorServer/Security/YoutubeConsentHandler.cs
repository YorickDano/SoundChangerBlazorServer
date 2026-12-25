using System.Security.Claims;
using System.Text.Json;
using Google.Apis.Auth.OAuth2.Flows;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using SoundChanger.Infrastructure.OAuth;
using SoundChangerBlazorServer.Services.OAuth;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Handles incremental YouTube Music OAuth consent on the dedicated <c>YoutubeConsent</c>
/// Google scheme without modifying or re-issuing the caller's sign-in session cookie.
/// </summary>
public static class YoutubeConsentHandler
{
    private const string FailureReasonItemKey = "sc_yt_consent_failure";
    private static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromHours(1);

    public static async Task HandleCreatingTicketAsync(OAuthCreatingTicketContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var services = context.HttpContext.RequestServices;
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(YoutubeConsentHandler));
        var ct = context.HttpContext.RequestAborted;

        if (!context.Properties.Items.TryGetValue(AuthConstants.YoutubeConsentUserIdItem, out var expectedUserId)
            || string.IsNullOrWhiteSpace(expectedUserId))
        {
            FailConsent(context, OAuthCallbackFeedback.ReasonSignIn);
            return;
        }

        // Remote callbacks execute before AuthenticationMiddleware populates HttpContext.User.
        var auth = await context.HttpContext
            .AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme)
            .ConfigureAwait(false);
        var currentUser = CurrentUserClaims.TryRead(auth.Principal);
        if (currentUser is not { IsAuthenticated: true }
            || !string.Equals(currentUser.UserId, expectedUserId, StringComparison.Ordinal))
        {
            FailConsent(context, OAuthCallbackFeedback.ReasonSignIn);
            return;
        }

        var subject = ReadSubject(context);
        var consentedUserId = string.IsNullOrWhiteSpace(subject)
            ? null
            : AuthConstants.FormatGoogleUserId(subject);

        if (!string.Equals(consentedUserId, expectedUserId, StringComparison.Ordinal))
        {
            await RevokeAndFailAsync(context, services, expectedUserId, logger, OAuthCallbackFeedback.ReasonAccount, ct)
                .ConfigureAwait(false);
            return;
        }

        var grantedScope = ReadGrantedScope(context.TokenResponse);
        var scopes = (grantedScope ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!scopes.Contains(YoutubeScopes.ReadOnly, StringComparer.Ordinal))
        {
            await RevokeAndFailAsync(context, services, expectedUserId, logger, OAuthCallbackFeedback.ReasonScope, ct)
                .ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(context.AccessToken))
        {
            FailConsent(context, OAuthCallbackFeedback.ReasonExchange);
            return;
        }

        var timeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System;
        var lifetime = context.ExpiresIn is { } expiresIn && expiresIn > TimeSpan.Zero
            ? expiresIn
            : DefaultTokenLifetime;
        var expiresAtUtc = timeProvider.GetUtcNow().Add(lifetime);

        var tokenStore = services.GetRequiredService<IOAuthTokenStore>();
        await tokenStore.StoreTokensAsync(
            expectedUserId,
            context.AccessToken,
            context.RefreshToken,
            expiresAtUtc,
            grantedScope,
            ct).ConfigureAwait(false);
    }

    public static Task HandleTicketReceivedAsync(TicketReceivedContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // GoogleHandler.CreateTicketAsync ignores OAuthCreatingTicketContext.Result and
        // RemoteAuthenticationHandler ignores TicketReceivedContext.Result.Failure, so
        // handle rejected consent here and call HandleResponse() to skip SignInAsync.
        if (context.HttpContext.Items.TryGetValue(FailureReasonItemKey, out var value)
            && value is string failureReason)
        {
            var logger = context.HttpContext.RequestServices
                .GetService<ILoggerFactory>()
                ?.CreateLogger(typeof(YoutubeConsentHandler));
            logger?.LogWarning("YouTube consent failed ({Reason}).", failureReason);

            context.Response.Redirect(OAuthCallbackFeedback.BuildRedirect(
                OAuthCallbackFeedback.StatusFailed,
                failureReason));
            context.HandleResponse();
            return Task.CompletedTask;
        }

        // Skip SignInAsync completely so the sign-in cookie remains untouched.
        context.Response.Redirect(OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusOk));
        context.HandleResponse();
        return Task.CompletedTask;
    }

    private static async Task RevokeAndFailAsync(
        OAuthCreatingTicketContext context,
        IServiceProvider services,
        string userId,
        ILogger? logger,
        string reason,
        CancellationToken cancellationToken)
    {
        await YoutubeConnectionService.TryRevokeTokenAsync(
            services.GetService<IAuthorizationCodeFlow>(),
            userId,
            context.RefreshToken,
            context.AccessToken,
            logger,
            "Best-effort revocation of rejected YouTube consent token failed.",
            cancellationToken).ConfigureAwait(false);
        FailConsent(context, reason);
    }

    private static void FailConsent(OAuthCreatingTicketContext context, string reason)
    {
        context.HttpContext.Items[FailureReasonItemKey] = reason;
        context.Fail(reason);
    }

    public static Task HandleRemoteFailureAsync(RemoteFailureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var reason = MapFailureReason(context.Failure);
        var logger = context.HttpContext.RequestServices
            .GetService<ILoggerFactory>()
            ?.CreateLogger(typeof(YoutubeConsentHandler));
        logger?.LogWarning("YouTube consent failed ({Reason}).", reason);

        context.Response.Redirect(OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusFailed, reason));
        context.HandleResponse();
        return Task.CompletedTask;
    }

    internal static string MapFailureReason(Exception? failure)
    {
        var message = failure?.Message;
        if (message is not null
            && (string.Equals(message, OAuthCallbackFeedback.ReasonSignIn, StringComparison.Ordinal)
                || string.Equals(message, OAuthCallbackFeedback.ReasonAccount, StringComparison.Ordinal)
                || string.Equals(message, OAuthCallbackFeedback.ReasonScope, StringComparison.Ordinal)))
        {
            return message;
        }

        if (!string.IsNullOrWhiteSpace(message)
            && (message.Contains("state", StringComparison.OrdinalIgnoreCase)
                || message.Contains("correlation", StringComparison.OrdinalIgnoreCase)))
        {
            return OAuthCallbackFeedback.ReasonState;
        }

        if (failure?.Data.Contains("error") == true
            && string.Equals(failure.Data["error"]?.ToString(), "access_denied", StringComparison.OrdinalIgnoreCase))
        {
            return OAuthCallbackFeedback.ReasonDenied;
        }

        if (!string.IsNullOrWhiteSpace(message)
            && (message.Contains("access_denied", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Access was denied", StringComparison.OrdinalIgnoreCase)))
        {
            return OAuthCallbackFeedback.ReasonDenied;
        }

        return OAuthCallbackFeedback.ReasonExchange;
    }

    private static string? ReadSubject(OAuthCreatingTicketContext context)
    {
        var claimSub = context.Identity?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrWhiteSpace(claimSub))
        {
            return claimSub;
        }

        if (context.User.ValueKind == JsonValueKind.Object
            && context.User.TryGetProperty("sub", out var subElement)
            && subElement.ValueKind == JsonValueKind.String)
        {
            return subElement.GetString();
        }

        return null;
    }

    private static string? ReadGrantedScope(OAuthTokenResponse? tokenResponse)
    {
        var root = tokenResponse?.Response?.RootElement;
        if (root is not { ValueKind: JsonValueKind.Object })
        {
            return null;
        }

        return root.Value.TryGetProperty("scope", out var scopeElement)
            && scopeElement.ValueKind == JsonValueKind.String
            ? scopeElement.GetString()
            : null;
    }
}

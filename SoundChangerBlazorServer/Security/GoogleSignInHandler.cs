using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.Persistence;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.Security;

public static class GoogleSignInHandler
{
    public const string GuestWorkspaceItemKey = "guest_ws";
    public const string DeniedReasonItemKey = "sc_auth_denied";
    private const string SignInFailedItemKey = "sc_auth_failed";

    public static async Task HandleCreatingTicketAsync(OAuthCreatingTicketContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var logger = context.HttpContext.RequestServices
            .GetService<ILoggerFactory>()
            ?.CreateLogger(typeof(GoogleSignInHandler));

        var identity = context.Identity;
        if (identity is null)
        {
            logger?.LogWarning("Google sign-in failed: OAuth response produced no identity.");
            FailSignIn(context, "Google sign-in did not produce an identity.");
            return;
        }

        var sub = identity.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(sub))
        {
            logger?.LogWarning("Google sign-in failed: OAuth response did not include a subject identifier.");
            FailSignIn(context, "Google sign-in did not include a user identifier.");
            return;
        }

        var email = identity.FindFirst(ClaimTypes.Email)?.Value;
        if (!IsEmailVerified(context.User))
        {
            logger?.LogWarning(
                "Google sign-in denied: email address is not verified (email: {EmailSummary}).",
                LogRedaction.Summarize(email));
            context.HttpContext.Items[DeniedReasonItemKey] = true;
            FailSignIn(context, "Google account email is not verified.");
            return;
        }

        string? avatarUrl = null;
        if (context.User.ValueKind == JsonValueKind.Object
            && context.User.TryGetProperty("picture", out var pictureElement)
            && pictureElement.ValueKind == JsonValueKind.String)
        {
            var candidate = pictureElement.GetString();
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var pictureUri)
                && string.Equals(pictureUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                avatarUrl = candidate;
            }
        }

        var accessOptions = context.HttpContext.RequestServices
            .GetRequiredService<IOptions<AccessOptions>>()
            .Value;

        if (!accessOptions.IsEmailAllowed(email))
        {
            logger?.LogWarning(
                "Google sign-in denied: account is not on the allowed list (email: {EmailSummary}).",
                LogRedaction.Summarize(email));
            context.HttpContext.Items[DeniedReasonItemKey] = true;
            FailSignIn(context, "Account is not on the allowed list.");
            return;
        }

        var userId = AuthConstants.FormatGoogleUserId(sub);

        ReplaceClaim(identity, ClaimTypes.NameIdentifier, userId);

        var timeProvider = context.HttpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var authTimeMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        ReplaceClaim(identity, AuthConstants.AuthTimeClaim, authTimeMs);

        if (!string.IsNullOrWhiteSpace(avatarUrl))
        {
            ReplaceClaim(identity, AuthConstants.AvatarUrlClaim, avatarUrl);
        }

        var userWorkspaceKey = CurrentUserClaims.TryRead(new ClaimsPrincipal(identity))!.WorkspaceKey;

        var cancellationToken = context.HttpContext.RequestAborted;

        if (context.Properties.Items.TryGetValue(GuestWorkspaceItemKey, out var guestWorkspaceKey)
            && WorkspaceKey.IsValid(guestWorkspaceKey)
            && WorkspaceKey.IsGuest(guestWorkspaceKey))
        {
            var workspaceManager = context.HttpContext.RequestServices
                .GetRequiredService<IUserWorkspaceManager>();

            GuestAdoptionResult adoption;
            var adoptionThrew = false;
            try
            {
                adoption = await workspaceManager.MoveGuestWorkspaceToUserAsync(
                    guestWorkspaceKey!,
                    userWorkspaceKey,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                adoptionThrew = true;
                logger?.LogError(ex, "Guest workspace adoption failed; continuing sign-in.");
                adoption = new GuestAdoptionResult(GuestAdoptionStatus.Failed);
            }

            // Notify other guest tabs only after ASP.NET Core finishes SignInAsync and flushes
            // Set-Cookie headers (sc_auth + sc_ws delete) so reloaded tabs pick up the new identity.
            context.HttpContext.Response.OnCompleted(() =>
            {
                adoption.NotifyMoved();
                return Task.CompletedTask;
            });

            if (!adoptionThrew && adoption.RequiresAttention)
            {
                logger?.LogInformation(
                    "Guest workspace adoption finished with status {Status}: moved {MovedFiles} file(s), dropped {DroppedFiles} file(s) ({DroppedMegabytes:F2} MB) for quota, failed {FailedFiles} file(s).",
                    adoption.Status,
                    adoption.FilesMoved,
                    adoption.FilesDroppedForQuota,
                    Format.Megabytes(adoption.BytesDroppedForQuota),
                    adoption.FilesFailed);
            }
        }

        // Always delete sc_ws on sign-in: adoption is tracked server-side by guest key,
        // so the browser no longer needs sc_ws and cleanly switches to sc_auth.
        var isDevelopment = context.HttpContext.RequestServices
            .GetService<IHostEnvironment>()?.IsDevelopment() == true;
        GuestWorkspaceCookie.Delete(context.HttpContext, isDevelopment);
    }

    public static async Task ValidateCookiePrincipalAsync(CookieValidatePrincipalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var accessOptions = context.HttpContext.RequestServices
            .GetRequiredService<IOptions<AccessOptions>>()
            .Value;

        var email = context.Principal?.FindFirstValue(ClaimTypes.Email);
        if (!accessOptions.IsEmailAllowed(email))
        {
            var allowlistLogger = context.HttpContext.RequestServices
                .GetService<ILoggerFactory>()
                ?.CreateLogger(typeof(GoogleSignInHandler));
            allowlistLogger?.LogWarning(
                "Revoking session cookie: account is no longer on the allowed list (email: {EmailSummary}).",
                LogRedaction.Summarize(email));

            context.RejectPrincipal();
            await context.HttpContext
                .SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
                .ConfigureAwait(false);
            return;
        }

        var cutoffs = context.HttpContext.RequestServices.GetRequiredService<ISessionCutoffStore>();
        var workspaceOptions = context.HttpContext.RequestServices
            .GetRequiredService<IOptions<WorkspaceOptions>>()
            .Value;
        var timeProvider = context.HttpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;

        var verdict = await SessionPolicy.EvaluateAsync(
            context.Principal,
            cutoffs,
            workspaceOptions,
            timeProvider.GetUtcNow(),
            context.HttpContext.RequestAborted).ConfigureAwait(false);

        if (verdict == SessionVerdict.Valid)
        {
            return;
        }

        var logger = context.HttpContext.RequestServices
            .GetService<ILoggerFactory>()
            ?.CreateLogger(typeof(GoogleSignInHandler));
        logger?.LogWarning(
            "Revoking session cookie: {Reason} (email: {EmailSummary}).",
            verdict,
            LogRedaction.Summarize(email));

        context.RejectPrincipal();
        await context.HttpContext
            .SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
            .ConfigureAwait(false);
    }

    private static bool IsEmailVerified(JsonElement user)
    {
        if (user.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        // OIDC/v3 userinfo returns "email_verified"; Google OAuth v2 userinfo returns "verified_email".
        return (user.TryGetProperty("email_verified", out var oidcVerified) && oidcVerified.ValueKind == JsonValueKind.True)
            || (user.TryGetProperty("verified_email", out var v2Verified) && v2Verified.ValueKind == JsonValueKind.True);
    }

    public static Task HandleTicketReceivedAsync(TicketReceivedContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!context.HttpContext.Items.ContainsKey(SignInFailedItemKey))
        {
            return Task.CompletedTask;
        }

        // GoogleHandler.CreateTicketAsync does not inspect OAuthCreatingTicketContext.Result;
        // redirect and HandleResponse() here so SignInAsync never issues a session cookie.
        RedirectOnFailure(context.HttpContext, context.HttpContext.Items.ContainsKey(DeniedReasonItemKey));
        context.HandleResponse();
        return Task.CompletedTask;
    }

    public static Task HandleRemoteFailureAsync(RemoteFailureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var logger = context.HttpContext.RequestServices
            .GetService<ILoggerFactory>()
            ?.CreateLogger(typeof(GoogleSignInHandler));
        var isAllowlistDenied = context.HttpContext.Items.ContainsKey(DeniedReasonItemKey);

        if (isAllowlistDenied)
        {
            logger?.LogWarning("Google sign-in remote failure handled as allowlist denial.");
        }
        else
        {
            logger?.LogWarning(
                "Google sign-in remote failure ({FailureType}).",
                context.Failure?.GetType().Name ?? "Unknown");
        }

        RedirectOnFailure(context.HttpContext, isAllowlistDenied);
        context.HandleResponse();
        return Task.CompletedTask;
    }

    private static void RedirectOnFailure(HttpContext httpContext, bool isAllowlistDenied)
    {
        if (isAllowlistDenied)
        {
            httpContext.Response.Redirect("/auth/denied");
            return;
        }

        var requireSignIn = httpContext.RequestServices
            .GetService<IOptions<AccessOptions>>()
            ?.Value.RequireSignIn == true;
        httpContext.Response.Redirect(requireSignIn ? "/auth/error?reason=failed" : "/?auth=failed");
    }

    private static void FailSignIn(OAuthCreatingTicketContext context, string message)
    {
        context.HttpContext.Items[SignInFailedItemKey] = true;
        context.Fail(message);
    }

    private static void ReplaceClaim(ClaimsIdentity identity, string claimType, string value)
    {
        foreach (var existing in identity.FindAll(claimType).ToList())
        {
            identity.RemoveClaim(existing);
        }

        identity.AddClaim(new Claim(claimType, value));
    }
}

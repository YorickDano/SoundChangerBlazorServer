using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.Security;

public static class GoogleSignInHandler
{
    public const string GuestWorkspaceItemKey = "guest_ws";
    public const string DeniedReasonItemKey = "sc_auth_denied";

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
            context.Fail("Google sign-in did not produce an identity.");
            return;
        }

        var sub = identity.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(sub))
        {
            logger?.LogWarning("Google sign-in failed: OAuth response did not include a subject identifier.");
            context.Fail("Google sign-in did not include a user identifier.");
            return;
        }

        var email = identity.FindFirst(ClaimTypes.Email)?.Value;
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
            context.Fail("Account is not on the allowed list.");
            return;
        }

        var userId = sub.StartsWith("google:", StringComparison.Ordinal)
            ? sub
            : "google:" + sub;

        ReplaceClaim(identity, ClaimTypes.NameIdentifier, userId);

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

            var adoption = await workspaceManager.MoveGuestWorkspaceToUserAsync(
                guestWorkspaceKey!,
                userWorkspaceKey,
                cancellationToken).ConfigureAwait(false);

            // Notify other guest tabs only after ASP.NET Core finishes SignInAsync and flushes
            // Set-Cookie headers (sc_auth + sc_ws delete) so reloaded tabs pick up the new identity.
            context.HttpContext.Response.OnCompleted(() =>
            {
                adoption.NotifyMoved();
                return Task.CompletedTask;
            });

            if (adoption.FilesDroppedForQuota > 0)
            {
                logger?.LogInformation(
                    "Guest workspace adoption dropped {DroppedFiles} file(s) ({DroppedMegabytes:F2} MB) due to user storage quota; moved {MovedFiles} file(s).",
                    adoption.FilesDroppedForQuota,
                    Format.Megabytes(adoption.BytesDroppedForQuota),
                    adoption.FilesMoved);
            }
        }

        // Always delete sc_ws on sign-in so the browser cleanly switches to sc_auth
        // even if the Google challenge did not originate via /auth/google/login.
        GuestWorkspaceCookie.Delete(context.HttpContext);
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
            context.Response.Redirect("/auth/denied");
        }
        else
        {
            logger?.LogWarning(
                "Google sign-in remote failure ({FailureType}).",
                context.Failure?.GetType().Name ?? "Unknown");

            var requireSignIn = context.HttpContext.RequestServices
                .GetService<IOptions<AccessOptions>>()
                ?.Value.RequireSignIn == true;

            context.Response.Redirect(requireSignIn ? "/auth/error?reason=failed" : "/?auth=failed");
        }

        context.HandleResponse();
        return Task.CompletedTask;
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

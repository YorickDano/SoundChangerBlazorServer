using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public static class GoogleSignInHandler
{
    public const string GuestWorkspaceItemKey = "guest_ws";
    public const string DeniedReasonItemKey = "sc_auth_denied";

    public static async Task HandleCreatingTicketAsync(OAuthCreatingTicketContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var identity = context.Identity;
        if (identity is null)
        {
            context.Fail("Google sign-in did not produce an identity.");
            return;
        }

        var sub = identity.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(sub))
        {
            context.Fail("Google sign-in did not include a user identifier.");
            return;
        }

        var email = identity.FindFirst(ClaimTypes.Email)?.Value;
        var displayName = identity.FindFirst(ClaimTypes.Name)?.Value ?? email;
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
            context.HttpContext.Items[DeniedReasonItemKey] = true;
            context.Fail("Account is not on the allowed list.");
            return;
        }

        var userId = sub.StartsWith("google:", StringComparison.Ordinal)
            ? sub
            : "google:" + sub;
        var userWorkspaceKey = WorkspaceKey.ForUser(userId);

        ReplaceClaim(identity, ClaimTypes.NameIdentifier, userId);
        ReplaceClaim(identity, AuthConstants.WorkspaceKeyClaim, userWorkspaceKey);

        if (!string.IsNullOrWhiteSpace(avatarUrl))
        {
            ReplaceClaim(identity, AuthConstants.AvatarUrlClaim, avatarUrl);
        }

        var cancellationToken = context.HttpContext.RequestAborted;
        var userStore = context.HttpContext.RequestServices.GetRequiredService<IUserStore>();
        await userStore.UpsertAsync(userId, email, displayName, avatarUrl, cancellationToken)
            .ConfigureAwait(false);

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

            if (adoption.FilesDroppedForQuota > 0)
            {
                var logger = context.HttpContext.RequestServices
                    .GetService<ILoggerFactory>()
                    ?.CreateLogger(typeof(GoogleSignInHandler));

                logger?.LogInformation(
                    "Guest workspace adoption dropped {DroppedFiles} file(s) ({DroppedMegabytes:F2} MB) due to user storage quota; moved {MovedFiles} file(s).",
                    adoption.FilesDroppedForQuota,
                    adoption.BytesDroppedForQuota / 1024.0 / 1024.0,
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

        if (context.HttpContext.Items.ContainsKey(DeniedReasonItemKey))
        {
            context.Response.Redirect("/auth/denied");
        }
        else
        {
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

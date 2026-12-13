using System.Security.Claims;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public static class CurrentUserClaims
{
    public static CurrentUser? TryRead(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return null;
        }

        var isAuthenticated = principal.Identity?.IsAuthenticated == true;
        var userId = isAuthenticated
            ? principal.FindFirstValue(ClaimTypes.NameIdentifier)
            : null;

        var workspaceKey = principal.FindFirstValue(AuthConstants.WorkspaceKeyClaim);
        if (string.IsNullOrWhiteSpace(workspaceKey) && !string.IsNullOrWhiteSpace(userId))
        {
            workspaceKey = WorkspaceKey.ForUser(userId);
        }

        if (!WorkspaceKey.IsValid(workspaceKey))
        {
            return null;
        }

        var email = isAuthenticated ? principal.FindFirstValue(ClaimTypes.Email) : null;
        var displayName = isAuthenticated
            ? principal.FindFirstValue(ClaimTypes.Name) ?? email
            : null;
        var avatarUrl = isAuthenticated
            ? principal.FindFirstValue(AuthConstants.AvatarUrlClaim)
            : null;
        var clientIp = ReadClientIp(principal);
        var cookiesUnavailable = string.Equals(
            principal.FindFirstValue(AuthConstants.CookiesUnavailableClaim),
            "true",
            StringComparison.OrdinalIgnoreCase);

        return new CurrentUser(
            workspaceKey!,
            userId,
            isAuthenticated,
            email,
            displayName,
            avatarUrl,
            cookiesUnavailable,
            clientIp);
    }

    public static CurrentUser ReadOrCreateGuest(ClaimsPrincipal? principal)
    {
        var existing = TryRead(principal);
        if (existing is not null)
        {
            return existing;
        }

        return new CurrentUser(
            WorkspaceKey.CreateGuest(),
            UserId: null,
            IsAuthenticated: false,
            Email: null,
            DisplayName: null,
            AvatarUrl: null,
            CookiesUnavailable: true,
            ClientIp: ReadClientIp(principal));
    }

    private static string? ReadClientIp(ClaimsPrincipal? principal)
    {
        var clientIp = principal?.FindFirstValue(AuthConstants.ClientIpClaim);
        return string.IsNullOrWhiteSpace(clientIp) ? null : clientIp;
    }
}

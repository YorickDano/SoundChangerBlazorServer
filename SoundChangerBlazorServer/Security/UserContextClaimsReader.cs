using System.Security.Claims;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public static class UserContextClaimsReader
{
    public static UserContextSnapshot? TryFromPrincipal(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return null;
        }

        var isAuthenticated = principal.Identity?.IsAuthenticated == true;
        var userId = isAuthenticated
            ? principal.FindFirstValue(ClaimTypes.NameIdentifier)
            : null;

        var workspaceKey = principal.FindFirstValue(WorkspaceClaims.WorkspaceKey);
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
            ? principal.FindFirstValue(WorkspaceClaims.AvatarUrl)
            : null;
        var clientIp = principal.FindFirstValue(WorkspaceClaims.ClientIp);
        var cookiesUnavailable = string.Equals(
            principal.FindFirstValue(WorkspaceClaims.CookiesUnavailable),
            "true",
            StringComparison.OrdinalIgnoreCase);

        return new UserContextSnapshot(
            workspaceKey!,
            userId,
            isAuthenticated,
            email,
            displayName,
            avatarUrl,
            cookiesUnavailable,
            string.IsNullOrWhiteSpace(clientIp) ? null : clientIp);
    }

    public static UserContextSnapshot FromPrincipalOrFallback(ClaimsPrincipal? principal)
    {
        var existing = TryFromPrincipal(principal);
        if (existing is not null)
        {
            return existing;
        }

        return new UserContextSnapshot(
            WorkspaceKey.CreateGuest(),
            UserId: null,
            IsAuthenticated: false,
            Email: null,
            DisplayName: null,
            AvatarUrl: null,
            CookiesUnavailable: true);
    }
}

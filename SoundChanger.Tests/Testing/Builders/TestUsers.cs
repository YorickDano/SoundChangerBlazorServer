using System.Globalization;
using System.Security.Claims;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Testing.Builders;

internal static class TestUsers
{
    public static ClaimsPrincipal Authenticated(
        string userId = "google:user-1",
        string email = "user1@example.com",
        string? name = null,
        string? avatarUrl = null,
        string? workspaceKey = null,
        string? clientIp = null,
        string authenticationType = "Google",
        DateTimeOffset? authTime = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Email, email)
        };

        if (authTime is { } issuedAt)
        {
            claims.Add(new Claim(AuthConstants.AuthTimeClaim,
                issuedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            claims.Add(new Claim(ClaimTypes.Name, name));
        }

        if (!string.IsNullOrWhiteSpace(avatarUrl))
        {
            claims.Add(new Claim(AuthConstants.AvatarUrlClaim, avatarUrl));
        }

        if (!string.IsNullOrWhiteSpace(workspaceKey))
        {
            claims.Add(new Claim(AuthConstants.WorkspaceKeyClaim, workspaceKey));
        }

        if (!string.IsNullOrWhiteSpace(clientIp))
        {
            claims.Add(new Claim(AuthConstants.ClientIpClaim, clientIp));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType));
    }

    public static ClaimsPrincipal Guest(
        string? workspaceKey = null,
        string? clientIp = null,
        bool cookiesUnavailable = false)
    {
        var claims = new List<Claim>
        {
            new(AuthConstants.WorkspaceKeyClaim, workspaceKey ?? WorkspaceKey.CreateGuest())
        };

        if (!string.IsNullOrWhiteSpace(clientIp))
        {
            claims.Add(new Claim(AuthConstants.ClientIpClaim, clientIp));
        }

        if (cookiesUnavailable)
        {
            claims.Add(new Claim(AuthConstants.CookiesUnavailableClaim, "true"));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims));
    }

    public static CurrentUser GuestSnapshot(string? clientIp = null, string? workspaceKey = null) =>
        new(
            workspaceKey ?? WorkspaceKey.CreateGuest(),
            UserId: null,
            IsAuthenticated: false,
            Email: null,
            DisplayName: null,
            AvatarUrl: null,
            ClientIp: clientIp);

    public static CurrentUser UserSnapshot(
        string userId,
        string? clientIp = "203.0.113.7",
        string? email = null) =>
        new(
            WorkspaceKey.ForUser(userId),
            userId,
            IsAuthenticated: true,
            Email: email,
            DisplayName: null,
            AvatarUrl: null,
            ClientIp: clientIp);
}

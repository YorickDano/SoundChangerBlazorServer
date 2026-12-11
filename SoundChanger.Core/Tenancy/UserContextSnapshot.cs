namespace SoundChanger.Core.Tenancy;

public sealed record UserContextSnapshot(
    string WorkspaceKey,
    string? UserId,
    bool IsAuthenticated,
    string? Email,
    string? DisplayName,
    string? AvatarUrl,
    bool CookiesUnavailable = false,
    string? ClientIp = null);

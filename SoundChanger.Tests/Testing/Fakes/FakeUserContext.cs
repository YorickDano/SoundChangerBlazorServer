using SoundChanger.Core.Tenancy;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeUserContext : IUserContext
{
    public FakeUserContext(CurrentUser user)
    {
        Current = user;
    }

    public CurrentUser Current { get; set; }

    public static FakeUserContext Authenticated(
        string userId = "google:user-1",
        string? email = "user1@example.com",
        string? displayName = "User One",
        string? avatarUrl = null,
        string? clientIp = null) =>
        new(new CurrentUser(
            WorkspaceKey.ForUser(userId),
            userId,
            IsAuthenticated: true,
            email,
            displayName,
            avatarUrl,
            CookiesUnavailable: false,
            ClientIp: clientIp));

    public static FakeUserContext Guest(
        string? workspaceKey = null,
        string? clientIp = null,
        bool cookiesUnavailable = false) =>
        new(new CurrentUser(
            workspaceKey ?? WorkspaceKey.CreateGuest(),
            UserId: null,
            IsAuthenticated: false,
            Email: null,
            DisplayName: null,
            AvatarUrl: null,
            CookiesUnavailable: cookiesUnavailable,
            ClientIp: clientIp));
}

using SoundChanger.Core.Tenancy;

namespace SoundChanger.Tests.TestHelpers;

internal sealed class FakeUserContext : IUserContext
{
    public FakeUserContext(UserContextSnapshot snapshot)
    {
        Current = snapshot;
    }

    public UserContextSnapshot Current { get; set; }

    public static FakeUserContext Authenticated(
        string userId = "google:user-1",
        string? email = "user1@example.com",
        string? displayName = "User One") =>
        new(new UserContextSnapshot(
            WorkspaceKey.ForUser(userId),
            userId,
            IsAuthenticated: true,
            email,
            displayName,
            AvatarUrl: null));

    public static FakeUserContext Guest(string? workspaceKey = null) =>
        new(new UserContextSnapshot(
            workspaceKey ?? WorkspaceKey.CreateGuest(),
            UserId: null,
            IsAuthenticated: false,
            Email: null,
            DisplayName: null,
            AvatarUrl: null));
}

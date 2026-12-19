using System.Security.Claims;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class CurrentUserClaimsTests
{
    [Fact]
    public void TryRead_ParsesAuthenticatedUserWithDerivedWorkspaceKey()
    {
        var principal = TestUsers.Authenticated(
            userId: "google:777",
            email: "alice@example.com",
            name: "Alice",
            avatarUrl: "https://example.test/a.png",
            clientIp: "198.51.100.7");

        var snapshot = CurrentUserClaims.TryRead(principal);

        Assert.NotNull(snapshot);
        Assert.True(snapshot.IsAuthenticated);
        Assert.Equal("google:777", snapshot.UserId);
        Assert.Equal(WorkspaceKey.ForUser("google:777"), snapshot.WorkspaceKey);
        Assert.Equal("Alice", snapshot.DisplayName);
        Assert.Equal("https://example.test/a.png", snapshot.AvatarUrl);
        Assert.Equal("198.51.100.7", snapshot.ClientIp);
    }

    [Fact]
    public void ReadOrCreateGuest_GeneratesGuestFallbackWithCookiesUnavailableWhenMissing()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        var snapshot = CurrentUserClaims.ReadOrCreateGuest(principal);

        Assert.False(snapshot.IsAuthenticated);
        Assert.True(WorkspaceKey.IsGuest(snapshot.WorkspaceKey));
        Assert.True(CurrentUserClaims.AreCookiesUnavailable(principal));
    }
}

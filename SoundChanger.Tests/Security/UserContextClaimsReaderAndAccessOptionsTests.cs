using System.Security.Claims;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class UserContextClaimsReaderAndAccessOptionsTests
{
    [Fact]
    public void TryFromPrincipal_ParsesAuthenticatedUserWithDerivedWorkspaceKey()
    {
        var principal = ClaimsPrincipalBuilder.Authenticated(
            userId: "google:777",
            email: "alice@example.com",
            name: "Alice",
            avatarUrl: "https://example.test/a.png",
            clientIp: "198.51.100.7");

        var snapshot = UserContextClaimsReader.TryFromPrincipal(principal);

        Assert.NotNull(snapshot);
        Assert.True(snapshot.IsAuthenticated);
        Assert.Equal("google:777", snapshot.UserId);
        Assert.Equal(WorkspaceKey.ForUser("google:777"), snapshot.WorkspaceKey);
        Assert.Equal("Alice", snapshot.DisplayName);
        Assert.Equal("https://example.test/a.png", snapshot.AvatarUrl);
        Assert.Equal("198.51.100.7", snapshot.ClientIp);
    }

    [Fact]
    public void FromPrincipalOrFallback_GeneratesGuestFallbackWithCookiesUnavailableWhenMissing()
    {
        var snapshot = UserContextClaimsReader.FromPrincipalOrFallback(new ClaimsPrincipal(new ClaimsIdentity()));

        Assert.False(snapshot.IsAuthenticated);
        Assert.True(WorkspaceKey.IsGuest(snapshot.WorkspaceKey));
        Assert.True(snapshot.CookiesUnavailable);
    }

    [Theory]
    [InlineData("owner@example.com", true)]
    [InlineData("  OWNER@EXAMPLE.COM  ", true)]
    [InlineData("intruder@example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AccessOptions_IsEmailAllowed_EnforcesCaseInsensitiveAllowlist(string? email, bool expected)
    {
        var options = TestOptions.Access(o => o.AllowedEmails = ["  owner@example.com ", ""]);

        Assert.True(options.HasEmailAllowlist);
        Assert.Equal(expected, options.IsEmailAllowed(email));
    }

    [Fact]
    public void AccessOptions_EmptyAllowlist_AllowsAnyEmail()
    {
        var options = TestOptions.Access();

        Assert.False(options.HasEmailAllowlist);
        Assert.True(options.IsEmailAllowed(null));
        Assert.True(options.IsEmailAllowed("anyone@example.com"));
    }
}

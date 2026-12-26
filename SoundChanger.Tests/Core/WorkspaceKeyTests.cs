using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class WorkspaceKeyTests
{
    [Fact]
    public void ThrowIfInvalid_MessageDoesNotContainKey()
    {
        const string key = "g_sensitive!invalid";
        var error = Assert.Throws<ArgumentException>(() => WorkspaceKey.ThrowIfInvalid(key));
        Assert.DoesNotContain(key, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateGuest_ProducesValidHighEntropyUniqueGuestKeys()
    {
        var a = WorkspaceKey.CreateGuest();
        var b = WorkspaceKey.CreateGuest();

        Assert.NotEqual(a, b);
        Assert.True(WorkspaceKey.IsValid(a));
        Assert.True(WorkspaceKey.IsGuest(a));
        Assert.False(WorkspaceKey.IsUser(a));
        Assert.StartsWith("g_", a);
    }

    [Fact]
    public void ForUser_IsDeterministicAndDoesNotExposeRawEmailOrId()
    {
        var userId = "google:1029384756";
        var key1 = WorkspaceKey.ForUser(userId);
        var key2 = WorkspaceKey.ForUser(userId);
        var other = WorkspaceKey.ForUser("google:9999999999");

        Assert.Equal(key1, key2);
        Assert.NotEqual(key1, other);
        Assert.True(WorkspaceKey.IsValid(key1));
        Assert.True(WorkspaceKey.IsUser(key1));
        Assert.False(WorkspaceKey.IsGuest(key1));
        Assert.DoesNotContain("1029384756", key1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("g_short")]
    [InlineData("../g_abcdefghijkl")]
    [InlineData("g_abc/defghijkl")]
    [InlineData("g_abc\\defghijkl")]
    [InlineData("x_abcdefghijklmno")]
    [InlineData("u_invalid!char123")]
    public void IsValid_RejectsMalformedOrTraversalKeys(string? candidate)
    {
        Assert.False(WorkspaceKey.IsValid(candidate));
    }
}

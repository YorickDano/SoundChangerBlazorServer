using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class AccessOptionsTests
{
    [Theory]
    [InlineData("owner@example.com", true)]
    [InlineData("  OWNER@EXAMPLE.COM  ", true)]
    [InlineData("intruder@example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsEmailAllowed_EnforcesCaseInsensitiveAllowlist(string? email, bool expected)
    {
        var options = TestOptions.Access(o => o.AllowedEmails = ["  owner@example.com ", ""]);

        Assert.True(options.HasEmailAllowlist);
        Assert.Equal(expected, options.IsEmailAllowed(email));
    }

    [Fact]
    public void EmptyAllowlist_AllowsAnyEmail()
    {
        var options = TestOptions.Access();

        Assert.False(options.HasEmailAllowlist);
        Assert.True(options.IsEmailAllowed(null));
        Assert.True(options.IsEmailAllowed("anyone@example.com"));
    }
}

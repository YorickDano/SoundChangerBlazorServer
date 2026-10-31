using SoundChanger.Core.OAuth;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Core;

public class OAuthStateServiceTests
{
    [Fact]
    public void Create_ReturnsStateThatCanBeValidatedOnce()
    {
        var service = new OAuthStateService(new FakeTimeProvider());

        var state = service.Create();

        Assert.False(string.IsNullOrWhiteSpace(state));
        Assert.True(service.Validate(state));
        Assert.False(service.Validate(state));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("unknown-state")]
    public void Validate_RejectsMissingOrUnknownState(string? state)
    {
        var service = new OAuthStateService(new FakeTimeProvider());

        Assert.False(service.Validate(state));
    }

    [Fact]
    public void Validate_RejectsExpiredState()
    {
        var clock = new FakeTimeProvider();
        var service = new OAuthStateService(clock);
        var state = service.Create();

        clock.Advance(TimeSpan.FromMinutes(11));

        Assert.False(service.Validate(state));
    }
}

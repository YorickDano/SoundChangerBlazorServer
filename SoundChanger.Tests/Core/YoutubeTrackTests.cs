using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class YoutubeTrackTests
{
    [Fact]
    public void Url_InvalidId_ReturnsEmpty_AndToStringDoesNotThrow()
    {
        var invalid = new YoutubeTrack { Id = "../bad-id", Title = "Invalid" };
        Assert.Equal(string.Empty, invalid.Url);
        Assert.NotEmpty(invalid.ToString());

        var valid = new YoutubeTrack { Id = "dQw4w9WgXcQ", Title = "Valid" };
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", valid.Url);
    }
}

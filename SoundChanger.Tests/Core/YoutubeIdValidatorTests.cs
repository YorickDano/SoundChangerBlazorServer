using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class YoutubeIdValidatorTests
{
    [Theory]
    [InlineData("dQw4w9WgXcQ")]
    [InlineData("H2vTrHc-OGk")]
    [InlineData("abc_123-XYZ")]
    public void IsValidVideoId_AcceptsValidIds(string videoId)
    {
        Assert.True(YoutubeIdValidator.IsValidVideoId(videoId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("short")]
    [InlineData("waytoolongvideoid")]
    [InlineData("../etc/pass")]
    [InlineData("abc def ghi")]
    public void IsValidVideoId_RejectsInvalidIds(string? videoId)
    {
        Assert.False(YoutubeIdValidator.IsValidVideoId(videoId));
    }
}

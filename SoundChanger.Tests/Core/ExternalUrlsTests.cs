using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class ExternalUrlsTests
{
    [Fact]
    public void YoutubeVideo_EscapesVideoId()
    {
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", ExternalUrls.YoutubeVideo("dQw4w9WgXcQ"));
        Assert.Equal("https://www.youtube.com/watch?v=a%26b%3Dc", ExternalUrls.YoutubeVideo("a&b=c"));
    }
}

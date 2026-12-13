using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Utils;

[TestCategory(TestCategory.Unit)]
public class YoutubeFormattingTests
{
    [Fact]
    public void FormatsDurationViewsPublishedYearAndMetaLine()
    {
        Assert.Equal("3:07", YoutubeFormatting.Duration(new TimeSpan(0, 3, 7)));
        Assert.Equal("1:05:09", YoutubeFormatting.Duration(new TimeSpan(1, 5, 9)));
        Assert.Equal("1.5K views", YoutubeFormatting.Views(1_500));
        Assert.Equal("1M views", YoutubeFormatting.Views(999_999));
        Assert.Equal("12M views", YoutubeFormatting.Views(12_400_000));
        Assert.Equal("2.3B views", YoutubeFormatting.Views(2_300_000_000));
        Assert.Equal("2025", YoutubeFormatting.PublishedYear(new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(
            "Artist · 1.5K views · 3:07",
            YoutubeFormatting.MetaLine("Artist", new TimeSpan(0, 3, 7), 1_500));
    }
}

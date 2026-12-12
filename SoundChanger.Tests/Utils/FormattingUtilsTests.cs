using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Utils;

[TestCategory(TestCategory.Unit)]
public class FormattingUtilsTests
{
    [Theory]
    [InlineData(1.0, "0 dB")]
    [InlineData(1.5, "+5 dB")]
    [InlineData(0.4, "-6 dB")]
    public void AudioFormatting_Decibels_FormatsSignedValues(double bassMultiplier, string expected)
    {
        Assert.Equal(expected, AudioFormatting.Decibels(bassMultiplier));
    }

    [Fact]
    public void AudioFormatting_FormatsPercentDurationAndSize()
    {
        Assert.Equal("50%", AudioFormatting.Percent(1.5, 1.0, 2.0));
        Assert.Equal("0%", AudioFormatting.Percent(1.5, 2.0, 2.0));
        Assert.Equal("—", AudioFormatting.Duration(TimeSpan.Zero));
        Assert.Equal("01:02:03", AudioFormatting.Duration(new TimeSpan(1, 2, 3)));
        Assert.Equal("03:05", AudioFormatting.ShortDuration(new TimeSpan(0, 3, 5)));
        Assert.Equal("2.5 MB", AudioFormatting.Size((long)(2.5 * 1024 * 1024)));
    }

    [Fact]
    public void YoutubeFormatting_FormatsDurationViewsPublishedAndMetaLine()
    {
        Assert.Equal("3:07", YoutubeFormatting.Duration(new TimeSpan(0, 3, 7)));
        Assert.Equal("1:05:09", YoutubeFormatting.Duration(new TimeSpan(1, 5, 9)));
        Assert.Equal("1.5K views", YoutubeFormatting.Views(1_500));
        Assert.Equal("12M views", YoutubeFormatting.Views(12_400_000));
        Assert.Equal("2.3B views", YoutubeFormatting.Views(2_300_000_000));
        Assert.Equal("2025", YoutubeFormatting.Published(new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(
            "Artist · 1.5K views · 3:07",
            YoutubeFormatting.MetaLine("Artist", new TimeSpan(0, 3, 7), 1_500));
    }
}

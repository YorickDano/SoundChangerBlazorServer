using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Utils;

[TestCategory(TestCategory.Unit)]
public class AudioFormattingTests
{
    [Theory]
    [InlineData(0.0, "0 dB")]
    [InlineData(5.0, "+5 dB")]
    [InlineData(-6.0, "-6 dB")]
    [InlineData(2.5, "+2.5 dB")]
    [InlineData(-0.02, "0 dB")]
    public void BassDecibels_FormatsSignedValues(double bassGainDb, string expected)
    {
        Assert.Equal(expected, AudioFormatting.BassDecibels(bassGainDb));
    }

    [Fact]
    public void FormatsSliderPercentDurationClockAndSize()
    {
        Assert.Equal("50%", AudioFormatting.SliderPercent(1.5, 1.0, 2.0));
        Assert.Equal("0%", AudioFormatting.SliderPercent(1.5, 2.0, 2.0));
        Assert.Equal("—", AudioFormatting.Duration(TimeSpan.Zero));
        Assert.Equal("01:02:03", AudioFormatting.Duration(new TimeSpan(1, 2, 3)));
        Assert.Equal("03:05", AudioFormatting.ShortDuration(new TimeSpan(0, 3, 5)));
        Assert.Equal("3:05", AudioFormatting.CompactDuration(new TimeSpan(0, 3, 5)));
        Assert.Equal("01:05.3", AudioFormatting.ClockWithTenths(65.34));
        Assert.Equal("00:00.0", AudioFormatting.ClockWithTenths(-1));
        Assert.Equal("2.5 MB", AudioFormatting.Size((long)(2.5 * 1024 * 1024)));
    }
}

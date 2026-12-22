using SoundChanger.Core.Audio;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class FfmpegProcessHelperTests
{
    [Theory]
    [InlineData(37_800, 32_000)]
    [InlineData(47_250, 44_100)]
    [InlineData(20_000, 16_000)]
    [InlineData(96_000, 48_000)]
    [InlineData(6_000, 8_000)]
    [InlineData(44_100, 44_100)]
    [InlineData(null, null)]
    public void ResolveMp3SampleRate_SnapsDownToMpegRates(int? inputRateHz, int? expectedRateHz)
    {
        var resolved = FfmpegProcessHelper.ResolveMp3SampleRate(inputRateHz);
        Assert.Equal(expectedRateHz, resolved);
    }
}

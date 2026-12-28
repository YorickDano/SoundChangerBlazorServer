using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioCutSettingsTests
{
    [Fact]
    public void Init_ClampsAndRoundsFades()
    {
        var high = new AudioCutSettings
        {
            FadeInSeconds = 11.456,
            FadeOutSeconds = 10.99,
            CrossfadeSeconds = 9.0,
            Mp3BitrateKbps = 999
        };

        Assert.Equal(AudioRanges.MaxFadeSeconds, high.FadeInSeconds);
        Assert.Equal(AudioRanges.MaxFadeSeconds, high.FadeOutSeconds);
        Assert.Equal(AudioRanges.MaxCrossfadeSeconds, high.CrossfadeSeconds);
        Assert.Equal(AudioRanges.MaxMp3BitrateKbps, high.Mp3BitrateKbps);

        var lowAndNaN = new AudioCutSettings
        {
            FadeInSeconds = -1.0,
            FadeOutSeconds = double.NaN,
            CrossfadeSeconds = double.PositiveInfinity,
            Mp3BitrateKbps = 32
        };

        Assert.Equal(0.0, lowAndNaN.FadeInSeconds);
        Assert.Equal(0.0, lowAndNaN.FadeOutSeconds);
        Assert.Equal(0.0, lowAndNaN.CrossfadeSeconds);
        Assert.Equal(AudioRanges.MinMp3BitrateKbps, lowAndNaN.Mp3BitrateKbps);
    }

    [Theory]
    [InlineData(-0.01, 1.0)]
    [InlineData(0.0, -1.0)]
    [InlineData(double.NaN, 1.0)]
    [InlineData(0.0, double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity, 1.0)]
    public void Init_NonFiniteOrNegativeTime_Throws(double start, double end)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioCutSettings
        {
            StartSeconds = start,
            EndSeconds = end
        });
    }

    [Fact]
    public void Init_RoundsTimesToMs()
    {
        var settings = new AudioCutSettings
        {
            StartSeconds = 1.23456,
            EndSeconds = 5.67891
        };

        Assert.Equal(1.235, settings.StartSeconds);
        Assert.Equal(5.679, settings.EndSeconds);
    }

    [Fact]
    public void With_AppliesNormalization()
    {
        var initial = new AudioCutSettings { StartSeconds = 1.0, EndSeconds = 5.0 };
        var updated = initial with
        {
            StartSeconds = 1.1119,
            FadeInSeconds = 15.0,
            FadeOutSeconds = -2.0,
            CrossfadeSeconds = 1.234,
            Mp3BitrateKbps = 64
        };

        Assert.Equal(1.112, updated.StartSeconds);
        Assert.Equal(AudioRanges.MaxFadeSeconds, updated.FadeInSeconds);
        Assert.Equal(0.0, updated.FadeOutSeconds);
        Assert.Equal(1.23, updated.CrossfadeSeconds);
        Assert.Equal(AudioRanges.MinMp3BitrateKbps, updated.Mp3BitrateKbps);
    }

    [Theory]
    [InlineData(0.0, 0.0, false)]
    [InlineData(5.0, 5.0, false)]
    [InlineData(6.0, 5.0, false)]
    [InlineData(1.0, 1.001, true)]
    public void HasValidRange_EndNotAfterStart_IsFalse(double start, double end, bool expected)
    {
        var settings = new AudioCutSettings { StartSeconds = start, EndSeconds = end };
        Assert.Equal(expected, settings.HasValidRange);
    }
}

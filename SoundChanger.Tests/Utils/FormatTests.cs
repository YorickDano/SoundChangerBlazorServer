using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Utils;

[TestCategory(TestCategory.Unit)]
public class FormatTests
{
    [Theory]
    [InlineData(0.0, "0 dB")]
    [InlineData(5.0, "+5 dB")]
    [InlineData(-6.0, "-6 dB")]
    [InlineData(2.5, "+2.5 dB")]
    [InlineData(-0.02, "0 dB")]
    public void BassDecibels_FormatsSignedValues(double bassGainDb, string expected)
    {
        Assert.Equal(expected, Format.BassDecibels(bassGainDb));
    }

    [Theory]
    [InlineData(0.0, "0 st")]
    [InlineData(4.0, "+4 st")]
    [InlineData(-7.0, "-7 st")]
    [InlineData(3.86, "+3.9 st")]
    [InlineData(-0.02, "0 st")]
    public void PitchSemitones_FormatsSignedValues(double semitones, string expected)
    {
        Assert.Equal(expected, Format.PitchSemitones(semitones));
    }

    [Fact]
    public void PresetSummary_DescribesNonDefaultParameters()
    {
        Assert.Equal("Tempo 1.25x · Pitch 1.25x", Format.PresetSummary(BuiltInAudioPresets.Nightcore));
        Assert.Equal("Bass +6 dB", Format.PresetSummary(BuiltInAudioPresets.BassBoosted));
        Assert.Equal("Flat (default)", Format.PresetSummary(AudioPreset.Create("flat", "Flat")));
    }

    [Fact]
    public void FormatsSliderPercentDurationClockSizeAndYoutubeMetadata()
    {
        Assert.Equal("50%", Format.SliderPercent(1.5, 1.0, 2.0));
        Assert.Equal("0%", Format.SliderPercent(1.5, 2.0, 2.0));
        Assert.Equal("—", Format.Duration(TimeSpan.Zero));
        Assert.Equal(string.Empty, Format.Duration(null, string.Empty));
        Assert.Equal("0:00", Format.Duration(TimeSpan.Zero, "0:00"));
        Assert.Equal("1:02:03", Format.Duration(new TimeSpan(1, 2, 3)));
        Assert.Equal("3:05", Format.Duration(new TimeSpan(0, 3, 5)));
        Assert.Equal("01:05.3", Format.ClockWithTenths(65.34));
        Assert.Equal("00:00.0", Format.ClockWithTenths(-1));
        Assert.Equal("2.5 MB", Format.Size((long)(2.5 * 1024 * 1024)));
        Assert.Equal("2.0 / 10 MB", Format.WorkspaceStorage(2L * 1024 * 1024, 10L * 1024 * 1024));
        Assert.Equal("1.5K views", Format.Views(1_500));
        Assert.Equal("1M views", Format.Views(999_999));
        Assert.Equal("12M views", Format.Views(12_400_000));
        Assert.Equal("2.3B views", Format.Views(2_300_000_000));
        Assert.Equal("2025", Format.PublishedYear(new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData("Ada Lovelace", null, "AL")]
    [InlineData("Madonna", null, "M")]
    [InlineData(null, "guest@example.com", "G")]
    [InlineData("   ", null, "?")]
    public void UserInitials_ComputesExpectedInitials(string? displayName, string? email, string expected)
    {
        Assert.Equal(expected, Format.UserInitials(displayName, email));
    }
}

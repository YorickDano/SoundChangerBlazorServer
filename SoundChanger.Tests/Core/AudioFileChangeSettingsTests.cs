using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioFileChangeSettingsTests
{
    [Fact]
    public void Normalize_ClampsAndRoundsValues()
    {
        var settings = new AudioFileChangeSettings
        {
            Tempo = 5.123,
            Pitch = 0.001,
            Volume = -2,
            Bass = 5.5,
            Quality = 1.5,
            Mp3Bitrate = 999
        };

        settings.Normalize();

        Assert.Equal(AudioProcessor.MaxTempo, settings.Tempo);
        Assert.Equal(AudioProcessor.MinPitch, settings.Pitch);
        Assert.Equal(0.0, settings.Volume);
        Assert.Equal(2.0, settings.Bass);
        Assert.Equal(1.0, settings.Quality);
        Assert.Equal(320, settings.Mp3Bitrate);
    }

    [Fact]
    public void Normalize_ClampsLowTempoAndHighPitchUsingDedicatedBounds()
    {
        var settings = new AudioFileChangeSettings
        {
            Tempo = 0.05,
            Pitch = 4.0
        };

        settings.Normalize();

        Assert.Equal(AudioProcessor.MinTempo, settings.Tempo);
        Assert.Equal(AudioProcessor.MaxPitch, settings.Pitch);
    }

    [Theory]
    [InlineData(26460, 44100, 24000)]
    [InlineData(22050, 44100, 22050)]
    [InlineData(11025, 44100, 11025)]
    [InlineData(36000, 48000, 32000)]
    [InlineData(5000, 44100, 8000)]
    public void SnapToMpegSampleRate_ReturnsNearestValidMpegRate(int target, int source, int expected)
    {
        Assert.Equal(expected, AudioProcessor.SnapToMpegSampleRate(target, source));
    }
}

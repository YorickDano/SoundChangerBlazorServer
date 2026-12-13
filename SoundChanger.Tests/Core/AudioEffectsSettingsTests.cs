using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioEffectsSettingsTests
{
    [Fact]
    public void Normalize_ClampsAndRoundsValues()
    {
        var settings = new AudioEffectsSettings
        {
            Tempo = 5.123,
            Pitch = 0.001,
            Volume = -2,
            BassGainDb = 25.5,
            Quality = 1.5,
            Mp3BitrateKbps = 999
        };

        settings.Normalize();

        Assert.Equal(AudioProcessor.MaxTempo, settings.Tempo);
        Assert.Equal(AudioProcessor.MinPitch, settings.Pitch);
        Assert.Equal(0.0, settings.Volume);
        Assert.Equal(AudioProcessor.MaxBassGainDb, settings.BassGainDb);
        Assert.Equal(1.0, settings.Quality);
        Assert.Equal(AudioProcessor.MaxMp3BitrateKbps, settings.Mp3BitrateKbps);
    }

    [Fact]
    public void Normalize_ClampsLowTempoHighPitchAndNegativeBassUsingDedicatedBounds()
    {
        var settings = new AudioEffectsSettings
        {
            Tempo = 0.05,
            Pitch = 4.0,
            BassGainDb = -25.0
        };

        settings.Normalize();

        Assert.Equal(AudioProcessor.MinTempo, settings.Tempo);
        Assert.Equal(AudioProcessor.MaxPitch, settings.Pitch);
        Assert.Equal(AudioProcessor.MinBassGainDb, settings.BassGainDb);
    }

    [Fact]
    public void ResetEffects_RestoresNeutralDefaults()
    {
        var settings = new AudioEffectsSettings
        {
            Tempo = 1.5,
            Pitch = 0.8,
            Volume = 2.0,
            BassGainDb = 6.0,
            Quality = 0.5
        };

        settings.ResetEffects();

        Assert.Equal(1.0, settings.Tempo);
        Assert.Equal(1.0, settings.Pitch);
        Assert.Equal(1.0, settings.Volume);
        Assert.Equal(0.0, settings.BassGainDb);
        Assert.Equal(1.0, settings.Quality);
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

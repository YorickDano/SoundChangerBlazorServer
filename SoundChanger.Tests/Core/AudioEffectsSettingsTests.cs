using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioEffectsSettingsTests
{
    [Fact]
    public void Create_ClampsAndRoundsValues()
    {
        var settings = AudioEffectsSettings.Create(
            tempo: 5.123,
            pitch: 0.001,
            volume: -2,
            bassGainDb: 25.5,
            quality: 1.5,
            mp3BitrateKbps: 999);

        Assert.Equal(AudioRanges.MaxTempo, settings.Tempo);
        Assert.Equal(AudioRanges.MinPitch, settings.Pitch);
        Assert.Equal(0.0, settings.Volume);
        Assert.Equal(AudioRanges.MaxBassGainDb, settings.BassGainDb);
        Assert.Equal(1.0, settings.Quality);
        Assert.Equal(AudioRanges.MaxMp3BitrateKbps, settings.Mp3BitrateKbps);
    }

    [Fact]
    public void Create_ClampsLowTempoHighPitchNegativeBassAndMinimumBitrate()
    {
        var settings = AudioEffectsSettings.Create(
            tempo: 0.05,
            pitch: 4.0,
            bassGainDb: -25.0,
            mp3BitrateKbps: 64);

        Assert.Equal(AudioRanges.MinTempo, settings.Tempo);
        Assert.Equal(AudioRanges.MaxPitch, settings.Pitch);
        Assert.Equal(AudioRanges.MinBassGainDb, settings.BassGainDb);
        Assert.Equal(AudioRanges.MinMp3BitrateKbps, settings.Mp3BitrateKbps);
        Assert.Equal(128, AudioRanges.MinMp3BitrateKbps);
        Assert.Equal(192, AudioEffectsSettings.Default.Mp3BitrateKbps);
        Assert.Equal(192, new AudioCutSettings().Mp3BitrateKbps);
    }

    [Fact]
    public void WithResetEffects_RestoresNeutralDefaultsAndPreservesFormat()
    {
        var settings = new AudioEffectsSettings
        {
            Tempo = 1.5,
            Pitch = 0.8,
            Volume = 2.0,
            BassGainDb = 6.0,
            Quality = 0.5,
            OutputFormat = AudioOutputFormat.Wav,
            Mp3BitrateKbps = 256
        };

        var reset = settings.WithResetEffects();

        Assert.Equal(1.0, reset.Tempo);
        Assert.Equal(1.0, reset.Pitch);
        Assert.Equal(1.0, reset.Volume);
        Assert.Equal(0.0, reset.BassGainDb);
        Assert.Equal(1.0, reset.Quality);
        Assert.Equal(AudioOutputFormat.Wav, reset.OutputFormat);
        Assert.Equal(256, reset.Mp3BitrateKbps);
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

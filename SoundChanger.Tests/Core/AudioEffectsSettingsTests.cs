using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;

namespace SoundChanger.Tests.Core;

public class AudioEffectsSettingsTests
{
    [Fact]
    public void Init_ClampsAndRoundsValues()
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

        Assert.Equal(AudioRanges.MaxTempo, settings.Tempo);
        Assert.Equal(AudioRanges.MinPitch, settings.Pitch);
        Assert.Equal(0.0, settings.Volume);
        Assert.Equal(AudioRanges.MaxBassGainDb, settings.BassGainDb);
        Assert.Equal(1.0, settings.Quality);
        Assert.Equal(AudioRanges.MaxMp3BitrateKbps, settings.Mp3BitrateKbps);
    }

    [Fact]
    public void Init_ClampsLowTempoHighPitchNegativeBassAndMinimumBitrate()
    {
        var settings = new AudioEffectsSettings
        {
            Tempo = 0.05,
            Pitch = 4.0,
            BassGainDb = -25.0,
            Mp3BitrateKbps = 64
        };

        Assert.Equal(AudioRanges.MinTempo, settings.Tempo);
        Assert.Equal(AudioRanges.MaxPitch, settings.Pitch);
        Assert.Equal(AudioRanges.MinBassGainDb, settings.BassGainDb);
        Assert.Equal(AudioRanges.MinMp3BitrateKbps, settings.Mp3BitrateKbps);
        Assert.Equal(128, AudioRanges.MinMp3BitrateKbps);
        Assert.Equal(192, AudioEffectsSettings.Default.Mp3BitrateKbps);
        Assert.Equal(192, new AudioCutSettings().Mp3BitrateKbps);
    }

    [Fact]
    public void With_OutOfRangeTempo_Clamps()
    {
        var updated = AudioEffectsSettings.Default with { Tempo = 99.0 };
        Assert.Equal(AudioRanges.MaxTempo, updated.Tempo);
    }

    [Fact]
    public void Init_NaN_FallsBackToDefault()
    {
        var settings = new AudioEffectsSettings
        {
            Tempo = double.NaN,
            Pitch = double.PositiveInfinity,
            Volume = double.NegativeInfinity,
            BassGainDb = double.NaN,
            Quality = double.NaN
        };

        Assert.Equal(AudioRanges.DefaultTempo, settings.Tempo);
        Assert.Equal(AudioRanges.DefaultPitch, settings.Pitch);
        Assert.Equal(AudioRanges.DefaultVolume, settings.Volume);
        Assert.Equal(AudioRanges.DefaultBassGainDb, settings.BassGainDb);
        Assert.Equal(AudioRanges.DefaultQuality, settings.Quality);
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

    [Theory]
    [InlineData(320, 11_025, 64)]
    [InlineData(320, 12_000, 64)]
    [InlineData(320, 22_050, 160)]
    [InlineData(320, 24_000, 160)]
    [InlineData(128, 22_050, 128)]
    [InlineData(320, 44_100, 320)]
    [InlineData(320, 0, 320)]
    public void EffectiveMp3BitrateKbps_CapsForMpeg2AndMpeg25Rates(int requested, int outputRate, int expected)
    {
        Assert.Equal(expected, AudioRanges.EffectiveMp3BitrateKbps(requested, outputRate));
    }

    [Theory]
    [InlineData(44_100, 1.0, 44_100)]
    [InlineData(44_100, double.NaN, 44_100)]
    [InlineData(44_100, 0.7, 32_000)]
    [InlineData(44_100, 0.5, 22_050)]
    [InlineData(44_100, 0.25, 11_025)]
    [InlineData(48_000, 0.75, 32_000)]
    [InlineData(8_000, 0.25, 8_000)]
    [InlineData(0, 0.5, 0)]
    public void ResolveOutputSampleRate_MatchesMpegSnapping(int sourceRate, double quality, int expected)
    {
        Assert.Equal(expected, AudioRanges.ResolveOutputSampleRate(sourceRate, quality));
    }

    [Theory]
    [InlineData(-30.0, 0.0316)]
    [InlineData(-6.0, 0.5012)]
    [InlineData(0.0, 1.0)]
    [InlineData(6.0, 1.9953)]
    [InlineData(20.0, 10.0)]
    [InlineData(30.0, 31.6228)]
    public void VolumeDbConversions_RoundTripAccurately(double db, double expectedLinear)
    {
        var linear = AudioRanges.VolumeDbToLinear(db);
        Assert.Equal(expectedLinear, linear);
        Assert.Equal(db, AudioRanges.LinearToVolumeDb(linear));
    }

    [Fact]
    public void VolumeDbConversions_HandleBoundsAndInvalidInputs()
    {
        Assert.Equal(AudioRanges.DefaultVolume, AudioRanges.VolumeDbToLinear(double.NaN));
        Assert.Equal(AudioRanges.DefaultVolumeDb, AudioRanges.LinearToVolumeDb(double.NaN));
        Assert.Equal(AudioRanges.MinVolumeDb, AudioRanges.LinearToVolumeDb(0.0));
        Assert.Equal(AudioRanges.MaxVolume, AudioRanges.VolumeDbToLinear(50.0));
        Assert.Equal(AudioRanges.VolumeDbToLinear(AudioRanges.MinVolumeDb), AudioRanges.VolumeDbToLinear(-50.0));
    }

    [Theory]
    [InlineData(320, 28_000, 1.0, 160)]
    [InlineData(320, 14_000, 1.0, 64)]
    [InlineData(320, 44_100, 0.5, 160)]
    [InlineData(320, 44_100, 0.25, 64)]
    [InlineData(320, 44_100, 1.0, 320)]
    [InlineData(320, null, 1.0, 320)]
    public void ResolveEffectiveMp3BitrateKbps_SnapsNonMpegSourceRatesConsistently(
        int requested,
        int? sourceRate,
        double quality,
        int expected)
    {
        Assert.Equal(expected, AudioRanges.ResolveEffectiveMp3BitrateKbps(requested, sourceRate, quality));
    }
}

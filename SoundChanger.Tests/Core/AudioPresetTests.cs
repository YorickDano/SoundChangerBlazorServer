using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioPresetTests
{
    [Theory]
    [InlineData(-12, 0.5)]
    [InlineData(-1, 0.9439)]
    [InlineData(0, 1.0)]
    [InlineData(1, 1.0595)]
    [InlineData(7, 1.4983)]
    [InlineData(12, 2.0)]
    public void SemitonesToPitchRatio_MatchesEqualTemperament(double semitones, double expectedRatio)
    {
        Assert.Equal(expectedRatio, AudioRanges.SemitonesToPitchRatio(semitones));
    }

    [Fact]
    public void SemitoneConversion_ClampsOutOfRangeAndHandlesNonFinite()
    {
        Assert.Equal(0.5, AudioRanges.SemitonesToPitchRatio(-24));
        Assert.Equal(2.0, AudioRanges.SemitonesToPitchRatio(24));
        Assert.Equal(1.0, AudioRanges.SemitonesToPitchRatio(double.NaN));
        Assert.Equal(1.0, AudioRanges.SemitonesToPitchRatio(double.PositiveInfinity));

        Assert.Equal(-12.0, AudioRanges.PitchRatioToSemitones(0.1));
        Assert.Equal(12.0, AudioRanges.PitchRatioToSemitones(4.0));
        Assert.Equal(0.0, AudioRanges.PitchRatioToSemitones(1.0));
        Assert.Equal(0.0, AudioRanges.PitchRatioToSemitones(0));
        Assert.Equal(0.0, AudioRanges.PitchRatioToSemitones(double.NaN));
    }

    [Fact]
    public void PitchRatioToSemitones_RoundTripsIntegerSemitones()
    {
        for (var st = AudioRanges.MinPitchSemitones; st <= AudioRanges.MaxPitchSemitones; st++)
        {
            var ratio = AudioRanges.SemitonesToPitchRatio(st);
            var roundTripped = AudioRanges.PitchRatioToSemitones(ratio);
            Assert.Equal(st, Math.Round(roundTripped));
        }
    }

    [Fact]
    public void BuiltInPresets_HaveExpectedValuesAndPreserveExportSettings()
    {
        Assert.Equal(4, BuiltInAudioPresets.All.Count);

        var current = new AudioEffectsSettings
        {
            Tempo = 1.5,
            Pitch = 0.7,
            Volume = 2.0,
            BassGainDb = -4.0,
            Quality = 0.5,
            OutputFormat = AudioOutputFormat.Wav,
            Mp3BitrateKbps = 320
        };

        var nightcore = BuiltInAudioPresets.Nightcore.ApplyTo(current);
        Assert.Equal(1.25, nightcore.Tempo);
        Assert.Equal(1.25, nightcore.Pitch);
        Assert.Equal(1.0, nightcore.Volume);
        Assert.Equal(0.0, nightcore.BassGainDb);
        Assert.Equal(1.0, nightcore.Quality);
        Assert.Equal(AudioOutputFormat.Wav, nightcore.OutputFormat);
        Assert.Equal(320, nightcore.Mp3BitrateKbps);
        Assert.True(BuiltInAudioPresets.Nightcore.Matches(nightcore));
        Assert.False(BuiltInAudioPresets.Slowed.Matches(nightcore));

        Assert.Equal(0.85, BuiltInAudioPresets.Slowed.Tempo);
        Assert.Equal(0.85, BuiltInAudioPresets.Slowed.Pitch);
        Assert.Equal(1.2, BuiltInAudioPresets.SpedUp.Tempo);
        Assert.Equal(1.2, BuiltInAudioPresets.SpedUp.Pitch);
        Assert.Equal(6.0, BuiltInAudioPresets.BassBoosted.BassGainDb);
    }

    [Fact]
    public void TryNormalizeName_SanitizesWhitespaceControlCharsAndLength()
    {
        Assert.True(AudioPreset.TryNormalizeName("  Late \t\n night\u0007  vibe  ", out var cleaned, out _));
        Assert.Equal("Late night vibe", cleaned);

        Assert.False(AudioPreset.TryNormalizeName("   \r\n\t ", out _, out var emptyError));
        Assert.NotEmpty(emptyError);

        Assert.False(AudioPreset.TryNormalizeName(new string('a', AudioPreset.MaxNameLength + 1), out _, out var lengthError));
        Assert.Contains(AudioPreset.MaxNameLength.ToString(), lengthError, StringComparison.Ordinal);
    }

    [Fact]
    public void TryCreateFromUntrusted_ClampsValuesAndSanitizesIds()
    {
        var sanitized = AudioPreset.TryCreateFromUntrusted(
            id: "../bad id!",
            name: "  My Preset ",
            tempo: 99,
            pitch: double.NaN,
            volume: -5,
            bassGainDb: 50,
            quality: 0.01);

        Assert.NotNull(sanitized);
        Assert.Equal("My Preset", sanitized.Name);
        Assert.DoesNotContain("/", sanitized.Id, StringComparison.Ordinal);
        Assert.DoesNotContain(" ", sanitized.Id, StringComparison.Ordinal);
        Assert.Equal(AudioRanges.MaxTempo, sanitized.Tempo);
        Assert.Equal(AudioRanges.DefaultPitch, sanitized.Pitch);
        Assert.Equal(AudioRanges.MinVolume, sanitized.Volume);
        Assert.Equal(AudioRanges.MaxBassGainDb, sanitized.BassGainDb);
        Assert.Equal(AudioRanges.MinQuality, sanitized.Quality);

        Assert.Null(AudioPreset.TryCreateFromUntrusted("ok-id", "   ", 1, 1, 1, 0, 1));
    }

    [Fact]
    public void Matches_DistinguishesCloseSemitoneAndRatioPitches()
    {
        var plusFourSt = AudioPreset.Create("st4", "+4 st", pitch: AudioRanges.SemitonesToPitchRatio(4));
        var plusOneSt = AudioPreset.Create("st1", "+1 st", pitch: AudioRanges.SemitonesToPitchRatio(1));

        Assert.True(plusFourSt.Matches(new AudioEffectsSettings { Pitch = 1.2599 }));
        Assert.False(plusFourSt.Matches(new AudioEffectsSettings { Pitch = 1.26 }));
        Assert.True(plusOneSt.Matches(new AudioEffectsSettings { Pitch = 1.0595 }));
        Assert.False(plusOneSt.Matches(new AudioEffectsSettings { Pitch = 1.06 }));
    }
}

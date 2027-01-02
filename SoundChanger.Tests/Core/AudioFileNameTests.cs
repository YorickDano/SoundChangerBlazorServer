using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;

namespace SoundChanger.Tests.Core;

public class AudioFileNameTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    public void Sanitize_UsesFallbackForEmptyNames(string? value)
    {
        Assert.Equal("audio", AudioFileName.Sanitize(value));
    }

    [Fact]
    public void Sanitize_RemovesInvalidFileNameCharacters()
    {
        var result = AudioFileName.Sanitize("My/Song: Part 1*?\"<>|");

        Assert.DoesNotContain('/', result);
        Assert.DoesNotContain(':', result);
        Assert.DoesNotContain('*', result);
        Assert.DoesNotContain('?', result);
        Assert.DoesNotContain('"', result);
        Assert.DoesNotContain('<', result);
        Assert.DoesNotContain('>', result);
        Assert.DoesNotContain('|', result);
    }

    [Fact]
    public void Sanitize_TruncatesLongNames()
    {
        var result = AudioFileName.Sanitize(new string('a', 100), maxLength: 20);

        Assert.Equal(20, result.Length);
        Assert.Equal(new string('a', 20), result);
    }

    [Fact]
    public void ForEffects_IncludesSettingsSummary()
    {
        var settings = new AudioEffectsSettings
        {
            Tempo = 1.25,
            Pitch = 0.9,
            Volume = 2,
            Quality = 0.5,
            Mp3BitrateKbps = 128,
            OutputFormat = AudioOutputFormat.Mp3
        };

        var result = AudioFileName.ForEffects("My/Song", settings);

        Assert.StartsWith("My_Song T-1.25_P-0.9_V-2_Q-0.5_mp3-128k ", result);
    }

    [Fact]
    public void ForEffects_UsesEffectiveBitrate()
    {
        var settings = new AudioEffectsSettings
        {
            Quality = 0.5,
            Mp3BitrateKbps = 320,
            OutputFormat = AudioOutputFormat.Mp3
        };

        var result = AudioFileName.ForEffects("Song", settings, effectiveMp3BitrateKbps: 160);

        Assert.StartsWith("Song T-1_P-1_V-1_Q-0.5_mp3-160k ", result);
    }

    [Fact]
    public void ForEffects_IncludesBassDecibelsWhenNonDefault()
    {
        var settings = new AudioEffectsSettings
        {
            Tempo = 1.0,
            Pitch = 1.0,
            Volume = 1.0,
            BassGainDb = 5.0,
            Quality = 1.0,
            OutputFormat = AudioOutputFormat.Wav
        };

        var result = AudioFileName.ForEffects("Song", settings);

        Assert.StartsWith("Song T-1_P-1_V-1_B-+5dB_Q-1_wav ", result);
    }

    [Fact]
    public void ForCut_WithSettings_IncludesModeRangeAndFormat()
    {
        var settings = new AudioCutSettings
        {
            StartSeconds = 2.5,
            EndSeconds = 14.75,
            Mode = AudioCutMode.RemoveSelection,
            OutputFormat = AudioOutputFormat.Mp3,
            Mp3BitrateKbps = 256
        };

        var result = AudioFileName.ForCut("My/Song", settings);

        Assert.StartsWith("My_Song Cut_Remove_2.5-14.75_mp3-256k ", result);
    }

    [Theory]
    [InlineData(AudioOutputFormat.Flac, 256, "flac")]
    [InlineData(AudioOutputFormat.Opus, 256, "opus-256k")]
    [InlineData(AudioOutputFormat.M4a, 192, "m4a-192k")]
    public void ForEffectsAndCut_FormatsNewExportTags(AudioOutputFormat format, int bitrate, string expectedTag)
    {
        var effects = AudioFileName.ForEffects("Song", new AudioEffectsSettings
        {
            OutputFormat = format,
            Mp3BitrateKbps = bitrate
        });
        var cut = AudioFileName.ForCut("Song", new AudioCutSettings
        {
            StartSeconds = 1,
            EndSeconds = 5,
            OutputFormat = format,
            Mp3BitrateKbps = bitrate
        });

        Assert.StartsWith($"Song T-1_P-1_V-1_Q-1_{expectedTag} ", effects);
        Assert.StartsWith($"Song Cut_Keep_1-5_{expectedTag} ", cut);
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("COM1")]
    [InlineData("LPT9")]
    [InlineData("CON.remix")]
    [InlineData("CON .")]
    [InlineData("nul.backup.v2")]
    [InlineData("COM1 .track")]
    [InlineData("lpt9.mix")]
    public void Sanitize_PrefixesWindowsReservedDeviceNames(string reserved)
    {
        var result = AudioFileName.Sanitize(reserved);

        Assert.NotEqual(reserved, result, StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith("_", result);
    }

    [Fact]
    public void Sanitize_ReservedPrefixTruncatedAtSpaceAndDot_IsStillPrefixed()
    {
        var result = AudioFileName.Sanitize("COM1 .track", maxLength: 6);

        Assert.Equal("_COM1", result);
    }

    [Fact]
    public void Sanitize_DoesNotSplitSurrogatePairAtBoundary()
    {
        var prefix = new string('a', 19);
        var input = prefix + "\U0001F3B5tail";

        var result = AudioFileName.Sanitize(input, maxLength: 20);

        Assert.Equal(prefix, result);
        Assert.False(char.IsHighSurrogate(result[^1]));
    }

    [Fact]
    public void Sanitize_SurrogateOnlyAtMaxLengthOne_FallsBackWithinMaxLength()
    {
        var result = AudioFileName.Sanitize("\U0001F3B5", maxLength: 1);

        Assert.Equal("a", result);
        Assert.False(char.IsHighSurrogate(result[^1]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n\0")]
    public void ToTitle_ReturnsUntitledForEmptyOrControlOnlyInput(string? value)
    {
        Assert.Equal("Untitled", AudioFileName.ToTitle(value));
    }

    [Fact]
    public void ToTitle_TruncatesLongStringsToMaxTitleLength()
    {
        var result = AudioFileName.ToTitle(new string('x', 2000));

        Assert.Equal(AudioFileName.MaxTitleLength, result.Length);
        Assert.Equal(new string('x', AudioFileName.MaxTitleLength), result);
    }

    [Fact]
    public void ToTitle_DoesNotSplitSurrogatePairAtBoundary()
    {
        var prefix = new string('a', AudioFileName.MaxTitleLength - 1);
        var input = prefix + "\U0001F3B5tail";

        var result = AudioFileName.ToTitle(input);

        Assert.Equal(prefix, result);
        Assert.False(char.IsHighSurrogate(result[^1]));
    }

    [Fact]
    public void ToTitle_ReplacesControlCharactersWithSpaces()
    {
        var result = AudioFileName.ToTitle("Track\nName\0Test");

        Assert.Equal("Track Name Test", result);
    }
}

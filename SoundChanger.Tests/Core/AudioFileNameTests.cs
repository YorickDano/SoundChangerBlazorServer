using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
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
    public void ForChange_IncludesSettingsSummary()
    {
        var settings = new AudioFileChangeSettings
        {
            Tempo = 1.25,
            Pitch = 0.9,
            Volume = 2,
            Quality = 0.5,
            Mp3Bitrate = 128,
            OutputFormat = AudioOutputFormat.Mp3
        };

        var result = AudioFileName.ForChange("My/Song", settings);

        Assert.StartsWith("My_Song T-1.25_P-0.9_V-2_Q-0.5_mp3-128k ", result);
    }

    [Fact]
    public void ForChange_IncludesBassWhenNonDefault()
    {
        var settings = new AudioFileChangeSettings
        {
            Tempo = 1.0,
            Pitch = 1.0,
            Volume = 1.0,
            Bass = 1.5,
            Quality = 1.0,
            OutputFormat = AudioOutputFormat.Wav
        };

        var result = AudioFileName.ForChange("Song", settings);

        Assert.StartsWith("Song T-1_P-1_V-1_B-1.5_Q-1_wav ", result);
    }

    [Fact]
    public void ForCut_UsesRangeSuffix()
    {
        var result = AudioFileName.ForCut("Song", 5, 10);

        Assert.StartsWith("Song Cutter_5_10 ", result);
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
            Mp3Bitrate = 256
        };

        var result = AudioFileName.ForCut("My/Song", settings);

        Assert.StartsWith("My_Song Cutter_Remove_2.5-14.75_mp3-256k ", result);
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("COM1")]
    [InlineData("LPT9")]
    public void Sanitize_PrefixesWindowsReservedDeviceNames(string reserved)
    {
        var result = AudioFileName.Sanitize(reserved);

        Assert.NotEqual(reserved, result, StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith("_", result);
    }

    [Fact]
    public void IsGeneratedCutFileName_MatchesGeneratedCutsAndIgnoresArbitraryTitles()
    {
        var cut = AudioFileName.ForCut("Song", new AudioCutSettings { StartSeconds = 1, EndSeconds = 5 }) + ".mp3";

        Assert.True(AudioFileName.IsGeneratedCutFileName(cut));
        Assert.False(AudioFileName.IsGeneratedCutFileName("Cutter demo.mp3"));
        Assert.False(AudioFileName.IsGeneratedCutFileName("Track cutter.wav"));
        Assert.False(AudioFileName.IsGeneratedCutFileName(null));
    }
}

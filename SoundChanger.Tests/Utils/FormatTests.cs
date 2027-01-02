using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChangerBlazorServer.Utils;

namespace SoundChanger.Tests.Utils;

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

    [Theory]
    [InlineData(0.0, "Mute")]
    [InlineData(1.0, "0 dB")]
    [InlineData(2.0, "+6 dB")]
    [InlineData(0.5, "-6 dB")]
    [InlineData(31.6228, "+30 dB")]
    public void VolumeDecibels_FormatsSignedValues(double linearVolume, string expected)
    {
        Assert.Equal(expected, Format.VolumeDecibels(linearVolume));
    }

    [Fact]
    public void PresetSummary_DescribesNonDefaultParameters()
    {
        Assert.Equal("Tempo 1.25x · Pitch 1.25x", Format.PresetSummary(BuiltInAudioPresets.Nightcore));
        Assert.Equal("Bass +6 dB", Format.PresetSummary(BuiltInAudioPresets.BassBoosted));
        Assert.Equal("Vol +6 dB", Format.PresetSummary(AudioPreset.Create("loud", "Loud", volume: 2.0)));
        Assert.Equal("Flat (default)", Format.PresetSummary(AudioPreset.Create("flat", "Flat")));
    }

    [Fact]
    public void FormatsDurationClockSizeAndYoutubeMetadata()
    {
        Assert.Equal("—", Format.Duration(TimeSpan.Zero));
        Assert.Equal(string.Empty, Format.Duration(null, string.Empty));
        Assert.Equal("0:00", Format.Duration(TimeSpan.Zero, "0:00"));
        Assert.Equal("1:02:03", Format.Duration(new TimeSpan(1, 2, 3)));
        Assert.Equal("3:05", Format.Duration(new TimeSpan(0, 3, 5)));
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

    [Fact]
    public void FormatsJobPercentEtaAndOperationLabel()
    {
        Assert.Equal(string.Empty, Format.JobPercent(null));
        Assert.Equal(string.Empty, Format.JobPercent(double.NaN));
        Assert.Equal("0%", Format.JobPercent(-5));
        Assert.Equal("42%", Format.JobPercent(41.6));
        Assert.Equal("100%", Format.JobPercent(105));

        Assert.Equal(string.Empty, Format.Eta(null));
        Assert.Equal(string.Empty, Format.Eta(TimeSpan.FromMilliseconds(500)));
        Assert.Equal("~12s", Format.Eta(TimeSpan.FromSeconds(11.2)));
        Assert.Equal("~2m", Format.Eta(TimeSpan.FromSeconds(120)));
        Assert.Equal("~2m 15s", Format.Eta(TimeSpan.FromSeconds(135)));

        Assert.Equal("YouTube download", Format.JobOperationLabel(AudioJobOperation.YoutubeDownload));
        Assert.Equal("Apply effects", Format.JobOperationLabel(AudioJobOperation.ApplyEffects));
        Assert.Equal("Cut audio", Format.JobOperationLabel(AudioJobOperation.Cut));
        Assert.Equal("Convert to MP3", Format.JobOperationLabel(AudioJobOperation.ConvertToMp3));

        Assert.Equal("YouTube", Format.JobOperationShortLabel(AudioJobOperation.YoutubeDownload));
        Assert.Equal("Effects", Format.JobOperationShortLabel(AudioJobOperation.ApplyEffects));
        Assert.Equal("Cut", Format.JobOperationShortLabel(AudioJobOperation.Cut));
        Assert.Equal("MP3", Format.JobOperationShortLabel(AudioJobOperation.ConvertToMp3));

        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(string.Empty, Format.JobElapsed(null, t0));
        Assert.Equal("<1s", Format.JobElapsed(t0, t0.AddMilliseconds(400)));
        Assert.Equal("12s", Format.JobElapsed(t0, t0.AddSeconds(12)));
        Assert.Equal("2m 5s", Format.JobElapsed(t0, t0.AddSeconds(125)));

        Assert.Equal("42.5%", Format.ProgressWidth(42.54));
        var runningJob = new AudioJobSnapshot(
            Guid.NewGuid(),
            AudioJobKind.Download,
            AudioJobOperation.YoutubeDownload,
            "Song",
            null,
            AudioJobStatus.Running,
            IsWaitingForGlobalSlot: false,
            Percent: 64.2,
            Eta: TimeSpan.FromSeconds(12),
            Stage: AudioJobStages.Downloading,
            SourceVideoId: "dQw4w9WgXcQ",
            SourceTrackId: null,
            ResultTrackId: null,
            ResultFileName: null,
            ResultDownloadUrl: null,
            ErrorMessage: null,
            CreatedUtc: t0,
            StartedUtc: t0,
            FinishedUtc: null);
        Assert.Equal("64% · ~12s", Format.JobMetric(runningJob));
        Assert.Equal("64%", Format.JobInlineBadge(runningJob));
        Assert.Equal("Loading · 64%", Format.JobInlineBadge(runningJob, "Loading"));
        Assert.Equal("Downloading from YouTube…", Format.JobStageText(runningJob, detailed: true));
    }
}

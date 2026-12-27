using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class YoutubeDownloadPolicyTests
{
    private static readonly AudioLimitsOptions Limits = new() { MaxTrackDurationMinutes = 30 };

    [Theory]
    [InlineData("PT4M13S", 253)]
    [InlineData("PT1H2M", 3720)]
    [InlineData("P0D", 0)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    [InlineData("not-a-duration", 0)]
    public void ParseIsoDuration_ParsesYoutubeDurations(string? value, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), YoutubeDurationParser.ParseIsoDuration(value));
    }

    [Fact]
    public void EnsureDownloadAllowed_AcceptsRegularTrackWithinLimit()
    {
        YoutubeDownloadPolicy.EnsureDownloadAllowed(TimeSpan.FromMinutes(4), "none", Limits);
        YoutubeDownloadPolicy.EnsureDownloadAllowed(TimeSpan.FromMinutes(30), null, Limits);
    }

    [Theory]
    [InlineData("live")]
    [InlineData("upcoming")]
    public void EnsureDownloadAllowed_RejectsLiveAndUpcomingBroadcasts(string liveBroadcastContent)
    {
        Assert.Throws<UserFacingException>(() =>
            YoutubeDownloadPolicy.EnsureDownloadAllowed(TimeSpan.FromMinutes(3), liveBroadcastContent, Limits));
    }

    [Fact]
    public void EnsureDownloadAllowed_RejectsUnknownAndTooLongDurations()
    {
        Assert.Throws<UserFacingException>(() =>
            YoutubeDownloadPolicy.EnsureDownloadAllowed(TimeSpan.Zero, "none", Limits));

        var ex = Assert.Throws<UserFacingException>(() =>
            YoutubeDownloadPolicy.EnsureDownloadAllowed(TimeSpan.FromMinutes(95), "none", Limits));
        Assert.Contains("95 min", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildDownloadArguments_EnforcesLimitsAndSeparator()
    {
        var limits = new AudioLimitsOptions
        {
            MaxDownloadMegabytes = 200,
            MaxTrackDurationMinutes = 25
        };

        var args = YoutubeDownloadPolicy.BuildDownloadArguments(limits, "dQw4w9WgXcQ", "/usr/bin/ffmpeg");

        AssertFlagValue(args, "-f", "bestaudio[ext=webm]/bestaudio[ext=m4a]");
        Assert.DoesNotContain("-x", args);
        Assert.DoesNotContain("--audio-format", args);
        AssertFlagValue(args, "--max-filesize", "200M");
        AssertFlagValue(args, "--match-filters", "duration <=? 1500 & !is_live");
        AssertFlagValue(args, "--socket-timeout", YoutubeDownloadPolicy.DefaultSocketTimeoutSeconds.ToString());
        AssertFlagValue(args, "--ffmpeg-location", "/usr/bin/ffmpeg");
        AssertFlagValue(args, "--print", "after_move:filepath");
        Assert.Contains("--no-playlist", args);
        Assert.Contains("--ignore-config", args);
        Assert.Contains("--no-plugin-dirs", args);
        Assert.Contains("--no-part", args);
        Assert.Contains("--newline", args);
        Assert.Contains("--progress", args);
        Assert.Contains(YtDlpProgressParser.DownloadTemplate, args);
        Assert.Contains(YtDlpProgressParser.PostProcessTemplate, args);
        Assert.DoesNotContain("--no-progress", args);
        Assert.Equal("--", args[^2]);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", args[^1]);

        var pathlessArgs = YoutubeDownloadPolicy.BuildDownloadArguments(limits, "dQw4w9WgXcQ", "ffmpeg");
        Assert.DoesNotContain("--ffmpeg-location", pathlessArgs);
    }

    [Fact]
    public void BuildPlaylistArguments_LimitsItemsAndSeparator()
    {
        var limits = new AudioLimitsOptions { MaxPlaylistItems = 75 };
        var args = YoutubeDownloadPolicy.BuildPlaylistArguments(limits, "PL1234567890");

        Assert.Contains("--ignore-config", args);
        Assert.Contains("--no-plugin-dirs", args);
        Assert.Contains("--flat-playlist", args);
        Assert.Contains("-J", args);
        AssertFlagValue(args, "--socket-timeout", YoutubeDownloadPolicy.DefaultSocketTimeoutSeconds.ToString());
        AssertFlagValue(args, "--playlist-items", "1:75");
        Assert.Equal("--", args[^2]);
        Assert.Equal("https://www.youtube.com/playlist?list=PL1234567890", args[^1]);
    }

    private static void AssertFlagValue(IReadOnlyList<string> args, string flag, string expectedValue)
    {
        var idx = -1;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == flag)
            {
                idx = i;
                break;
            }
        }

        Assert.True(idx >= 0 && idx + 1 < args.Count, $"Expected flag '{flag}' with a value.");
        Assert.Equal(expectedValue, args[idx + 1]);
    }
}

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
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), YoutubeDownloadPolicy.ParseIsoDuration(value));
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
        Assert.Throws<AudioLimitExceededException>(() =>
            YoutubeDownloadPolicy.EnsureDownloadAllowed(TimeSpan.FromMinutes(3), liveBroadcastContent, Limits));
    }

    [Fact]
    public void EnsureDownloadAllowed_RejectsUnknownAndTooLongDurations()
    {
        Assert.Throws<AudioLimitExceededException>(() =>
            YoutubeDownloadPolicy.EnsureDownloadAllowed(TimeSpan.Zero, "none", Limits));

        var ex = Assert.Throws<AudioLimitExceededException>(() =>
            YoutubeDownloadPolicy.EnsureDownloadAllowed(TimeSpan.FromMinutes(95), "none", Limits));
        Assert.Contains("95 min", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildDownloadOptions_SetsFilesizeDurationNoPlaylistAndSocketTimeout()
    {
        var limits = new AudioLimitsOptions
        {
            MaxDownloadMegabytes = 150,
            MaxTrackDurationMinutes = 25
        };

        var options = YoutubeDownloadPolicy.BuildDownloadOptions(limits);

        Assert.Equal("150M", options.MaxFilesize);
        Assert.Equal(["duration <=? 1500 & !is_live"], options.MatchFilters.Values);
        Assert.True(options.NoPlaylist);
        Assert.Equal(YoutubeDownloadPolicy.DefaultSocketTimeoutSeconds, options.SocketTimeout);
        Assert.True(options.IgnoreConfig);
    }

    [Fact]
    public void BuildPlaylistOptions_SetsSocketTimeoutPlaylistEndAndIgnoreConfig()
    {
        var limits = new AudioLimitsOptions { MaxPlaylistItems = 75 };
        var options = YoutubeDownloadPolicy.BuildPlaylistOptions(limits);

        Assert.Equal(YoutubeDownloadPolicy.DefaultSocketTimeoutSeconds, options.SocketTimeout);
        Assert.Equal("1:75", options.PlaylistItems);
        Assert.True(options.IgnoreConfig);
    }
}

using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class YtDlpProgressParserTests
{
    [Fact]
    public void TryParse_DownloadWithTotalAndEta_ScalesToNinetyPercent()
    {
        var ok = YtDlpProgressParser.TryParse("SC_DL:500|1000|NA|14.5", out var progress);

        Assert.True(ok);
        Assert.Equal("Downloading", progress.Stage);
        Assert.NotNull(progress.Percent);
        Assert.InRange(progress.Percent.Value, 44.9, 45.1);
        Assert.Equal(TimeSpan.FromSeconds(14.5), progress.Eta);
    }

    [Fact]
    public void TryParse_FallsBackToTotalEstimateAndHandlesUnknownSize()
    {
        Assert.True(YtDlpProgressParser.TryParse("SC_DL:250|NA|1000|30", out var estimated));
        Assert.NotNull(estimated.Percent);
        Assert.InRange(estimated.Percent.Value, 22.4, 22.6);
        Assert.Equal(TimeSpan.FromSeconds(30), estimated.Eta);

        Assert.True(YtDlpProgressParser.TryParse("SC_DL:250|NA|NA|NA", out var unknown));
        Assert.Null(unknown.Percent);
        Assert.Null(unknown.Eta);
        Assert.Equal("Downloading", unknown.Stage);
    }

    [Fact]
    public void TryParse_ClampsEtaAndParsesPostProcessStages()
    {
        Assert.True(YtDlpProgressParser.TryParse("SC_DL:100|1000|NA|999999", out var clamped));
        Assert.Equal(TimeSpan.FromHours(1), clamped.Eta);

        Assert.True(YtDlpProgressParser.TryParse("SC_PP:started", out var converting));
        Assert.Equal("Converting to MP3", converting.Stage);
        Assert.Null(converting.Eta);
        Assert.InRange(converting.Percent!.Value, 90, 95);

        Assert.True(YtDlpProgressParser.TryParse("SC_PP:finished", out var finalizing));
        Assert.Equal("Finalizing", finalizing.Stage);
        Assert.Equal(99.0, finalizing.Percent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain output line")]
    [InlineData("SC_DL:incomplete")]
    [InlineData("/tmp/workspace/dQw4w9WgXcQ.mp3")]
    public void TryParse_IgnoresNonProgressOrMalformedLines(string line)
    {
        Assert.False(YtDlpProgressParser.TryParse(line, out _));
    }
}

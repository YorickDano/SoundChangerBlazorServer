using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class YoutubeDownloaderTests
{
    [Fact]
    public async Task DownloadAudioAsync_UsesCatalogVideo_ForPreCheck()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var ytDlp = Substitute.For<IYtDlpRunner>();

        var unavailableCatalog = new FakeYoutubeCatalog { VideoResult = null };
        var downloaderUnavailable = new YoutubeDownloader(
            unavailableCatalog,
            new AudioLimitsOptions(),
            new ExternalToolsOptions(),
            ytDlp,
            NullLogger<YoutubeDownloader>.Instance);

        var unavailable = await Assert.ThrowsAsync<UserFacingException>(() =>
            downloaderUnavailable.DownloadAudioAsync("dQw4w9WgXcQ", dir.RootPath, ct));
        Assert.Contains("unavailable", unavailable.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, unavailableCatalog.GetVideoCalls);

        var liveCatalog = new FakeYoutubeCatalog
        {
            VideoResult = TestYoutubeData.Track(
                id: "dQw4w9WgXcQ",
                duration: TimeSpan.FromMinutes(3),
                liveBroadcastContent: "live")
        };
        var downloaderLive = new YoutubeDownloader(
            liveCatalog,
            new AudioLimitsOptions(),
            new ExternalToolsOptions(),
            ytDlp,
            NullLogger<YoutubeDownloader>.Instance);

        var live = await Assert.ThrowsAsync<UserFacingException>(() =>
            downloaderLive.DownloadAudioAsync("dQw4w9WgXcQ", dir.RootPath, ct));
        Assert.Contains("Live streams", live.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, liveCatalog.GetVideoCalls);
        await ytDlp.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, ct, default);
    }

    [Fact]
    public void TryGetPrintedFilePath_RejectsPathOutsideWorkDir()
    {
        using var dir = new TestDirectory();
        var workDir = dir.SubDirectory("work");
        var outsideFile = dir.WriteBytes("x.mp3", [1, 2, 3]);
        var insideFile = dir.WriteBytes(Path.Combine("work", "dQw4w9WgXcQ.mp3"), [1, 2, 3]);

        Assert.Null(YoutubeDownloader.TryGetPrintedFilePath("../x.mp3\n", workDir));
        Assert.Null(YoutubeDownloader.TryGetPrintedFilePath(outsideFile + "\n", workDir));
        Assert.Null(YoutubeDownloader.TryGetPrintedFilePath(Path.Combine(workDir, "missing.mp3"), workDir));
        Assert.Null(YoutubeDownloader.TryGetPrintedFilePath(string.Empty, workDir));

        var accepted = YoutubeDownloader.TryGetPrintedFilePath("warning line\n" + insideFile + "\n", workDir);
        Assert.Equal(Path.GetFullPath(insideFile), accepted);

        var acceptedRelative = YoutubeDownloader.TryGetPrintedFilePath("dQw4w9WgXcQ.mp3\n", workDir);
        Assert.Equal(Path.GetFullPath(insideFile), acceptedRelative);
    }

    [Fact]
    public async Task DownloadAudioAsync_RequiresExistingOutputDirectory()
    {
        var downloader = new YoutubeDownloader(
            new FakeYoutubeCatalog(),
            new AudioLimitsOptions(),
            new ExternalToolsOptions(),
            Substitute.For<IYtDlpRunner>(),
            NullLogger<YoutubeDownloader>.Instance);
        using var dir = new TestDirectory();
        var missingDir = Path.Combine(dir.RootPath, "does-not-exist");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            downloader.DownloadAudioAsync("dQw4w9WgXcQ", missingDir, TestContext.Current.CancellationToken));
    }
}

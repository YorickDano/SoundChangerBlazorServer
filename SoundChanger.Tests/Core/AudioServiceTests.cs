using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Enums;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class AudioServiceTests
{
    [Fact]
    public void AddAudio_AssignsIdsAndTracksCurrentFile()
    {
        using var dir = new TestDirectory();
        var service = CreateService(dir);

        service.AddAudio(AudioFileBuilder.Metadata("one", size: 1024));
        service.AddAudio(AudioFileBuilder.Metadata("two", size: 2048));

        Assert.True(service.Any());
        Assert.Equal(2, service.GetList().Count);
        Assert.Equal(2, service.GetCurrentFile().Id);
        Assert.Equal("two", service.GetCurrentFile().FileName);
        Assert.Equal(3, service.GetAllSize(SizeType.Kilobyte));
    }

    [Fact]
    public void Delete_RemovesFileAndFallsBackToPrevious()
    {
        using var dir = new TestDirectory();
        var first = AudioFileBuilder.Metadata("one");
        var second = AudioFileBuilder.Metadata("two");
        dir.WriteText("one.wav", "one");
        dir.WriteText("two.wav", "two");

        var service = CreateService(dir);
        service.AddAudio(first);
        service.AddAudio(second);

        service.Delete(second.Id);

        Assert.False(File.Exists(second.FilePath));
        Assert.Single(service.GetList());
        Assert.Same(first, service.GetCurrentFile());
    }

    [Fact]
    public void ReturnTo_UnknownId_Throws()
    {
        using var dir = new TestDirectory();
        var service = CreateService(dir);

        Assert.Throws<KeyNotFoundException>(() => service.ReturnTo(42));
    }

    [Fact]
    public async Task LoadAudio_AddsDownloadedFileToWorkspaceDirectory()
    {
        using var dir = new TestDirectory();
        var path = AudioTestFiles.WriteWave(dir.Path, "downloaded.wav");
        var downloader = new FakeYoutubeDownloader().WithDownloadResult(
            YoutubeDataBuilder.Video(title: "Downloaded title", channelTitle: "Artist - Topic"),
            path);
        var service = CreateService(dir, downloader);

        var loaded = await service.LoadAudio("video-id", TestContext.Current.CancellationToken);

        Assert.True(loaded);
        Assert.Equal(Path.GetFullPath(dir.Path), downloader.LastOutputDirectory);
        Assert.Single(service.GetList());
        Assert.Equal("video-id", service.GetCurrentFile().VideoId);
        Assert.Equal("Downloaded title", service.GetCurrentFile().Title);
        Assert.Equal("Artist", service.GetCurrentFile().Author);
        Assert.Equal("https://example.test/image.jpg", service.GetCurrentFile().ImageUrl);
        Assert.True(service.GetCurrentFile().Duration > TimeSpan.Zero);
    }

    [Fact]
    public async Task LoadAudio_ReusesExistingOriginalTrack()
    {
        using var dir = new TestDirectory();
        var path = AudioTestFiles.WriteWave(dir.Path, "downloaded.wav");
        var downloader = new FakeYoutubeDownloader().WithDownloadResult(
            new YoutubeVideo { Title = "Downloaded" },
            path);
        var service = CreateService(dir, downloader);
        var ct = TestContext.Current.CancellationToken;

        await service.LoadAudio("video-id", ct);
        await service.LoadAudio("video-id", ct);

        Assert.Equal(1, downloader.DownloadCalls);
        Assert.Single(service.GetList());
    }

    [Fact]
    public async Task LoadAudio_SkipsChangedVersionAndDownloadsOriginal()
    {
        using var dir = new TestDirectory();
        var changedPath = AudioTestFiles.WriteWave(dir.Path, "changed.wav");
        var originalPath = AudioTestFiles.WriteWave(dir.Path, "original.wav");
        var downloader = new FakeYoutubeDownloader().WithDownloadResult(
            new YoutubeVideo { Title = "Original" },
            originalPath);
        var service = CreateService(dir, downloader);
        service.AddAudio(AudioFileBuilder.Metadata(
            fileName: "changed",
            title: "Changed",
            videoId: "dQw4w9WgXcQ",
            isChanged: true,
            size: new FileInfo(changedPath).Length));

        var loaded = await service.LoadAudio("dQw4w9WgXcQ", TestContext.Current.CancellationToken);

        Assert.True(loaded);
        Assert.Equal(1, downloader.DownloadCalls);
        Assert.Equal(2, service.GetList().Count);
        Assert.False(service.GetCurrentFile().IsChanged);
        Assert.Equal("Original", service.GetCurrentFile().Title);
    }

    [Fact]
    public async Task LoadAudio_ReturnsFalseWhenDownloadFails()
    {
        using var dir = new TestDirectory();
        var service = CreateService(dir, new FakeYoutubeDownloader());

        Assert.False(await service.LoadAudio("missing", TestContext.Current.CancellationToken));
        Assert.Empty(service.GetList());
    }

    [Fact]
    public async Task ChangeSound_CreatesProcessedFile()
    {
        using var workspace = new TestWorkspace();
        workspace.AddWaveTrack("source.wav", seconds: 1.5, title: "Source");

        await workspace.AudioService.ChangeSound(
            AudioFileBuilder.WavChange(tempo: 1.1),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, workspace.AudioService.GetList().Count);
        Assert.True(workspace.AudioService.GetCurrentFile().IsChanged);
        Assert.Contains("T-1.1_P-1_V-1_Q-1_wav", workspace.AudioService.GetCurrentFile().FileName);
        Assert.True(File.Exists(workspace.AudioService.GetCurrentFile().FilePath));
    }

    [Fact]
    public async Task ChangeSound_WithExplicitSourceId_TargetsSpecifiedNonCurrentTrack()
    {
        using var workspace = new TestWorkspace();
        var first = workspace.AddWaveTrack("first.wav", seconds: 1.5, title: "First Song");
        var second = workspace.AddWaveTrack("second.wav", seconds: 1.5, title: "Second Song");
        Assert.Equal(second.Id, workspace.AudioService.GetCurrentFile().Id);

        await workspace.AudioService.ChangeSound(
            first.Id,
            AudioFileBuilder.WavChange(tempo: 1.2),
            TestContext.Current.CancellationToken);

        Assert.Equal("First Song", workspace.AudioService.GetCurrentFile().Title);
        Assert.True(workspace.AudioService.GetCurrentFile().IsChanged);
    }

    [Fact]
    public void SeparateInstances_AreCompletelyIsolated()
    {
        using var workspaceA = new TestWorkspace();
        using var workspaceB = new TestWorkspace();

        workspaceA.AddMetadataTrack("a");

        Assert.True(workspaceA.AudioService.Any());
        Assert.False(workspaceB.AudioService.Any());
        Assert.Empty(workspaceB.AudioService.GetList());
    }

    [Fact]
    public void Delete_DoesNotReuseIdsForSubsequentFiles()
    {
        using var workspace = new TestWorkspace();

        var first = workspace.AddMetadataTrack("one");
        var second = workspace.AddMetadataTrack("two");
        workspace.AudioService.Delete(second.Id);
        var third = workspace.AddMetadataTrack("three");

        Assert.Equal(1, first.Id);
        Assert.Equal(2, second.Id);
        Assert.Equal(3, third.Id);
    }

    [Fact]
    public void CanReturnToPrevious_TracksPositionInHistory()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.AudioService;

        Assert.False(service.CanReturnToPrevious());

        workspace.AddMetadataTrack("one");
        Assert.False(service.CanReturnToPrevious());

        workspace.AddMetadataTrack("two");
        Assert.True(service.CanReturnToPrevious());

        service.ReturnToPrevious();
        Assert.False(service.CanReturnToPrevious());
    }

    private static AudioService CreateService(TestDirectory dir, FakeYoutubeDownloader? downloader = null) =>
        new(new AudioStorageOptions { RootPath = dir.Path }, downloader ?? new FakeYoutubeDownloader());
}

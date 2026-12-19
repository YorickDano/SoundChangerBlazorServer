using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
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
    public void AddTrack_AssignsIdsAndTracksCurrentTrack()
    {
        using var dir = new TestDirectory();
        var service = CreateService(dir);

        service.AddTrack(TestAudioData.Metadata("one", sizeBytes: 1024));
        service.AddTrack(TestAudioData.Metadata("two", sizeBytes: 2048));

        Assert.True(service.HasTracks);
        Assert.Equal(2, service.GetTracks().Count);
        Assert.Equal(2, service.GetCurrentTrack()!.Id);
        Assert.Equal("two", service.GetCurrentTrack()!.FileNameWithoutExtension);
    }

    [Fact]
    public void DeleteTrack_RemovesFileAndFallsBackToPrevious()
    {
        using var dir = new TestDirectory();
        var first = TestAudioData.Metadata("one");
        var second = TestAudioData.Metadata("two");
        dir.WriteText("one.wav", "one");
        dir.WriteText("two.wav", "two");

        var service = CreateService(dir);
        service.AddTrack(first);
        service.AddTrack(second);

        service.DeleteTrack(second.Id);

        Assert.False(File.Exists(second.FullPath));
        Assert.Single(service.GetTracks());
        Assert.Same(first, service.GetCurrentTrack());
    }

    [Fact]
    public void SelectTrack_UnknownId_Throws()
    {
        using var dir = new TestDirectory();
        var service = CreateService(dir);

        Assert.Throws<KeyNotFoundException>(() => service.SelectTrack(42));
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_AddsDownloadedFileToWorkspaceDirectory()
    {
        using var dir = new TestDirectory();
        var path = AudioTestFiles.WriteWave(dir.RootPath, "downloaded.wav");
        var downloader = new FakeYoutubeDownloader().WithDownloadResult(
            TestYoutubeData.Video(title: "Downloaded title", channelTitle: "Artist - Topic"),
            path);
        var service = CreateService(dir, downloader);

        var loaded = await service.LoadYoutubeVideoAsync("video-id", TestContext.Current.CancellationToken);

        Assert.True(loaded);
        Assert.StartsWith(
            Path.Combine(Path.GetFullPath(dir.RootPath), ".dl") + Path.DirectorySeparatorChar,
            downloader.LastOutputDirectory,
            StringComparison.OrdinalIgnoreCase);
        Assert.Single(service.GetTracks());
        var current = service.GetCurrentTrack()!;
        Assert.Equal("video-id", current.VideoId);
        Assert.Equal("Downloaded title", current.Title);
        Assert.Equal("Artist", current.Author);
        Assert.Equal("https://example.test/image.jpg", current.ThumbnailUrl);
        Assert.True(current.Duration > TimeSpan.Zero);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_ReusesExistingOriginalTrack()
    {
        using var dir = new TestDirectory();
        var path = AudioTestFiles.WriteWave(dir.RootPath, "downloaded.wav");
        var downloader = new FakeYoutubeDownloader().WithDownloadResult(
            new YoutubeVideo { Title = "Downloaded" },
            path);
        var service = CreateService(dir, downloader);
        var ct = TestContext.Current.CancellationToken;

        await service.LoadYoutubeVideoAsync("video-id", ct);
        await service.LoadYoutubeVideoAsync("video-id", ct);

        Assert.Equal(1, downloader.DownloadCalls);
        Assert.Single(service.GetTracks());
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_SkipsProcessedVersionAndDownloadsOriginal()
    {
        using var dir = new TestDirectory();
        var changedPath = AudioTestFiles.WriteWave(dir.RootPath, "changed.wav");
        var originalPath = AudioTestFiles.WriteWave(dir.RootPath, "original.wav");
        var downloader = new FakeYoutubeDownloader().WithDownloadResult(
            new YoutubeVideo { Title = "Original" },
            originalPath);
        var service = CreateService(dir, downloader);
        service.AddTrack(TestAudioData.Metadata(
            fileNameWithoutExtension: "changed",
            title: "Changed",
            videoId: "dQw4w9WgXcQ",
            isProcessed: true,
            sizeBytes: new FileInfo(changedPath).Length));

        var loaded = await service.LoadYoutubeVideoAsync("dQw4w9WgXcQ", TestContext.Current.CancellationToken);

        Assert.True(loaded);
        Assert.Equal(1, downloader.DownloadCalls);
        Assert.Equal(2, service.GetTracks().Count);
        var current = service.GetCurrentTrack()!;
        Assert.False(current.IsProcessed);
        Assert.Equal("Original", current.Title);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_ReturnsFalseWhenDownloadFails()
    {
        using var dir = new TestDirectory();
        var service = CreateService(dir, new FakeYoutubeDownloader());

        Assert.False(await service.LoadYoutubeVideoAsync("missing", TestContext.Current.CancellationToken));
        Assert.Empty(service.GetTracks());
    }

    [Fact]
    public async Task ApplyEffectsAsync_CreatesProcessedFile()
    {
        using var workspace = new TestWorkspace();
        var source = workspace.AddWaveTrack("source.wav", seconds: 1.5, title: "Source");

        await workspace.AudioService.ApplyEffectsAsync(
            source.Id,
            TestAudioData.WavEffects(tempo: 1.1),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, workspace.AudioService.GetTracks().Count);
        var current = workspace.AudioService.GetCurrentTrack()!;
        Assert.True(current.IsProcessed);
        Assert.Contains("T-1.1_P-1_V-1_Q-1_wav", current.FileNameWithoutExtension);
        Assert.True(File.Exists(current.FullPath));
    }

    [Fact]
    public async Task ApplyEffectsAsync_WithExplicitSourceId_TargetsSpecifiedNonCurrentTrack()
    {
        using var workspace = new TestWorkspace();
        var first = workspace.AddWaveTrack("first.wav", seconds: 1.5, title: "First Song");
        var second = workspace.AddWaveTrack("second.wav", seconds: 1.5, title: "Second Song");
        Assert.Equal(second.Id, workspace.AudioService.GetCurrentTrack()!.Id);

        await workspace.AudioService.ApplyEffectsAsync(
            first.Id,
            TestAudioData.WavEffects(tempo: 1.2),
            TestContext.Current.CancellationToken);

        var current = workspace.AudioService.GetCurrentTrack()!;
        Assert.Equal("First Song", current.Title);
        Assert.True(current.IsProcessed);
    }

    [Fact]
    public void SeparateInstances_AreCompletelyIsolated()
    {
        using var workspaceA = new TestWorkspace();
        using var workspaceB = new TestWorkspace();

        workspaceA.AddMetadataTrack("a");

        Assert.True(workspaceA.AudioService.HasTracks);
        Assert.False(workspaceB.AudioService.HasTracks);
        Assert.Empty(workspaceB.AudioService.GetTracks());
    }

    [Fact]
    public void DeleteTrack_DoesNotReuseIdsForSubsequentFiles()
    {
        using var workspace = new TestWorkspace();

        var first = workspace.AddMetadataTrack("one");
        var second = workspace.AddMetadataTrack("two");
        workspace.AudioService.DeleteTrack(second.Id);
        var third = workspace.AddMetadataTrack("three");

        Assert.Equal(1, first.Id);
        Assert.Equal(2, second.Id);
        Assert.Equal(3, third.Id);
    }

    [Fact]
    public void CanSelectPreviousTrack_TracksPositionInHistory()
    {
        using var workspace = new TestWorkspace();
        var service = workspace.AudioService;

        Assert.False(service.CanSelectPreviousTrack());

        workspace.AddMetadataTrack("one");
        Assert.False(service.CanSelectPreviousTrack());

        workspace.AddMetadataTrack("two");
        Assert.True(service.CanSelectPreviousTrack());

        service.SelectPreviousTrack();
        Assert.False(service.CanSelectPreviousTrack());
    }

    [Fact]
    public async Task ApplyEffectsAsync_RejectsOutputLongerThanLimit()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.MaxOutputDurationMinutes = 0.1));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5);

        // 1.5 s at 0.1x tempo renders 15 s, over the 6 s limit.
        var ex = await Assert.ThrowsAsync<UserFacingException>(() => testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            TestAudioData.WavEffects(tempo: 0.1),
            TestContext.Current.CancellationToken));

        Assert.Contains("min", ex.Message, StringComparison.Ordinal);
        Assert.Single(testWs.AudioService.GetTracks());
        Assert.Single(testWs.Files);
    }

    [Fact]
    public async Task ApplyEffectsAsync_RejectsWhenEstimatedOutputExceedsQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.35));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5);

        await Assert.ThrowsAsync<UserFacingException>(() => testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            TestAudioData.WavEffects(),
            TestContext.Current.CancellationToken));

        Assert.Single(testWs.AudioService.GetTracks());
        Assert.Single(testWs.Files);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_DeletesDownloadedFileWhenActualSizeExceedsQuota()
    {
        // Quota 12 MB with MaxDownloadMegabytes 10 MB so the pre-check passes, then the
        // downloader writes a 13 MB file that triggers post-download quota cleanup.
        using var testWs = new TestWorkspace(
            limits: TestOptions.AudioLimits(o =>
            {
                o.GuestQuotaMegabytes = 12;
                o.MaxDownloadMegabytes = 10;
            }),
            downloader: FakeYoutubeDownloader.OversizedDownload(13 * 1024 * 1024));

        await Assert.ThrowsAsync<UserFacingException>(() =>
            testWs.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
        Assert.Empty(testWs.AudioService.GetTracks());
        Assert.Empty(testWs.UserWorkspace.GetReservedPaths());
    }

    [Fact]
    public async Task ApplyEffectsAsync_SnapshotsSettingsBeforeQueueingAndIgnoresSubsequentMutations()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentProcessingJobs = 1,
            MaxQueuedJobs = 5
        });
        var blockerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.RunAsync(
            WorkspaceKey.CreateGuest(),
            AudioJobKind.Processing,
            async _ =>
            {
                blockerStarted.TrySetResult();
                return await releaseBlocker.Task;
            },
            cancellationToken: ct);

        await blockerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        using var testWs = new TestWorkspace(jobScheduler: scheduler);
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.0);
        var liveSettings = TestAudioData.WavEffects(tempo: 1.0, pitch: 1.0);

        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        testWs.UserWorkspace.JobStateChanged += () =>
        {
            if (testWs.UserWorkspace.JobState == AudioJobState.Queued)
            {
                queued.TrySetResult();
            }
        };

        var exportTask = testWs.AudioService.ApplyEffectsAsync(source.Id, liveSettings, ct);
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        // Mutate the caller's live slider settings while the job is queued.
        liveSettings.Tempo = 0.1;
        liveSettings.Pitch = 2.0;
        liveSettings.OutputFormat = AudioOutputFormat.Mp3;

        releaseBlocker.SetResult(true);
        await blocker;
        await exportTask;

        var exported = testWs.AudioService.GetCurrentTrack()!;
        Assert.Equal(".wav", exported.Extension);
        Assert.Equal(1.0, exported.Tempo);
        Assert.Equal(1.0, exported.Pitch);
        Assert.InRange(exported.Duration.TotalSeconds, 0.85, 1.25);
    }

    [Fact]
    [RequiresFfmpeg]
    public async Task ApplyEffectsAsync_AllowsReEditingProcessedMp3LongerThanMaxTrackDurationWithinMaxOutputDuration()
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        // MaxTrackDuration = 1.8 s (0.03 min), MaxOutputDuration = 6 s (0.10 min).
        // Slowing a 1.5 s source to 0.5x creates a legitimate ~3.0 s processed MP3 (> MaxTrackDuration).
        // Re-editing that processed MP3 must succeed instead of failing with TrackTooLong.
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o =>
        {
            o.MaxTrackDurationMinutes = 0.03;
            o.MaxOutputDurationMinutes = 0.10;
        }));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5, populateDuration: true);

        await testWs.AudioService.ApplyEffectsAsync(
            source.Id,
            new AudioEffectsSettings { Tempo = 0.5, OutputFormat = AudioOutputFormat.Mp3, Mp3BitrateKbps = 128 },
            ct);

        var processed = testWs.AudioService.GetCurrentTrack()!;
        Assert.True(processed.IsProcessed);
        Assert.True(processed.Duration > testWs.UserWorkspace.Limits.MaxTrackDuration);

        await testWs.AudioService.ApplyEffectsAsync(
            processed.Id,
            new AudioEffectsSettings { Tempo = 1.0, Pitch = 1.1, OutputFormat = AudioOutputFormat.Mp3, Mp3BitrateKbps = 128 },
            ct);

        var reEdited = testWs.AudioService.GetCurrentTrack()!;
        Assert.NotEqual(processed.Id, reEdited.Id);
        Assert.InRange(reEdited.Duration.TotalSeconds, 2.5, 3.6);
    }

    [Fact]
    public async Task LoadYoutubeVideoAsync_CleansStagingOnFailureAndAvoidsRootFilenameCollision()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace();
        var userUpload = testWs.AddMp3StubTrack("dQw4w9WgXcQ.mp3", sizeBytes: 1024);

        string? capturedStagingDir = null;
        testWs.Downloader.OnDownload = (_, stagingDir, _) =>
        {
            capturedStagingDir = stagingDir;
            File.WriteAllBytes(Path.Combine(stagingDir, "dQw4w9WgXcQ.webm"), new byte[2048]);
            File.WriteAllBytes(Path.Combine(stagingDir, "dQw4w9WgXcQ.mp3.part"), new byte[512]);
            throw new OperationCanceledException("Simulated cancel");
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            testWs.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct));

        Assert.NotNull(capturedStagingDir);
        Assert.False(Directory.Exists(capturedStagingDir));
        Assert.Empty(testWs.UserWorkspace.GetReservedPaths());
        Assert.True(File.Exists(userUpload.FullPath));

        // Now simulate a successful download into staging when <id>.mp3 already exists in workspace root.
        testWs.Downloader.OnDownload = (videoId, stagingDir, _) =>
        {
            capturedStagingDir = stagingDir;
            var path = Path.Combine(stagingDir, $"{videoId}.mp3");
            File.WriteAllBytes(path, new byte[4096]);
            return Task.FromResult((new YoutubeVideo { Id = videoId, Title = "Downloaded Song" }, path));
        };

        var loaded = await testWs.AudioService.LoadYoutubeVideoAsync("dQw4w9WgXcQ", ct);
        Assert.True(loaded);
        Assert.False(Directory.Exists(capturedStagingDir));
        Assert.Equal(2, testWs.AudioService.GetTracks().Count);
        var current = testWs.AudioService.GetCurrentTrack()!;
        Assert.Equal("dQw4w9WgXcQ_2", current.FileNameWithoutExtension);
        Assert.True(File.Exists(current.FullPath));
        Assert.Equal(1024, new FileInfo(userUpload.FullPath).Length);
    }

    private static IAudioService CreateService(TestDirectory dir, FakeYoutubeDownloader? downloader = null)
    {
        var limits = new AudioLimitsOptions();
        var workspace = new UserWorkspace(
            WorkspaceKey.CreateGuest(),
            dir.RootPath,
            downloader ?? new FakeYoutubeDownloader(),
            new AudioJobScheduler(limits),
            limits: limits);
        return workspace.AudioService;
    }
}

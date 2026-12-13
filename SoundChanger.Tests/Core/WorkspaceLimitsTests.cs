using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class WorkspaceLimitsTests
{
    [Fact]
    public void EnsureSpaceAvailable_ThrowsWhenWriteWouldExceedGuestQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 1));
        testWs.AddMp3StubTrack("existing.mp3", sizeBytes: 600 * 1024);

        Assert.Equal(600 * 1024, testWs.Workspace.GetUsedBytes());
        testWs.Workspace.EnsureSpaceAvailable(300 * 1024);

        var ex = Assert.Throws<AudioLimitExceededException>(() => testWs.Workspace.EnsureSpaceAvailable(500 * 1024));
        Assert.Contains("storage limit", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QuotaBytes_UsesUserQuotaForSignedInWorkspaces()
    {
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 1;
            o.UserQuotaMegabytes = 3;
        });

        using var guest = new TestWorkspace(workspaceKey: WorkspaceKey.CreateGuest(), limits: limits);
        using var user = new TestWorkspace(workspaceKey: WorkspaceKey.ForUser("google:1"), limits: limits);

        Assert.Equal(1L * 1024 * 1024, guest.Workspace.QuotaBytes);
        Assert.Equal(3L * 1024 * 1024, user.Workspace.QuotaBytes);
    }

    [Fact]
    public async Task ChangeSound_RejectsOutputLongerThanLimit()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.MaxOutputDurationMinutes = 0.1));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5);

        // 1.5 s at 0.1x tempo renders 15 s, over the 6 s limit.
        var ex = await Assert.ThrowsAsync<AudioLimitExceededException>(() => testWs.AudioService.ChangeSound(
            source.Id,
            AudioFileBuilder.WavChange(tempo: 0.1),
            TestContext.Current.CancellationToken));

        Assert.Contains("min", ex.Message, StringComparison.Ordinal);
        Assert.Single(testWs.AudioService.GetList());
        Assert.Single(testWs.Files);
    }

    [Fact]
    public async Task ChangeSound_RejectsWhenEstimatedOutputExceedsQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.35));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() => testWs.AudioService.ChangeSound(
            source.Id,
            AudioFileBuilder.WavChange(),
            TestContext.Current.CancellationToken));

        Assert.Single(testWs.AudioService.GetList());
        Assert.Single(testWs.Files);
    }

    [Fact]
    public async Task Upload_RejectsFilesLargerThanUploadLimit()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.MaxUploadMegabytes = 0.001));
        var uploads = new AudioUploadService(testWs.Workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.ReadAsync(FakeBrowserFile.FromBytes("big.mp3", 4096), TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    public async Task Upload_RejectsFilesOverRemainingQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.01));
        testWs.AddMp3StubTrack("existing.mp3", sizeBytes: 8 * 1024);
        var uploads = new AudioUploadService(testWs.Workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.ReadAsync(FakeBrowserFile.FromBytes("song.mp3", 4 * 1024), TestContext.Current.CancellationToken));

        Assert.Single(testWs.Files);
    }

    [Fact]
    public async Task Upload_RejectsAndDeletesTracksLongerThanLimit()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.MaxTrackDurationMinutes = 0.01));
        var uploads = new AudioUploadService(testWs.Workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            uploads.ReadAsync(FakeBrowserFile.FromWave("long.wav", seconds: 1.5), TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    public async Task Upload_AcceptsFileWithinLimitsAndRecordsDuration()
    {
        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService(testWs.Workspace);

        var stored = await uploads.ReadAsync(
            FakeBrowserFile.FromWave("short.wav", seconds: 1.5),
            TestContext.Current.CancellationToken);

        Assert.True(File.Exists(stored.FilePath));
        Assert.InRange(stored.Duration.TotalSeconds, 1.4, 1.6);
        Assert.True(stored.SampleRate > 0);
        Assert.True(stored.Channels > 0);
    }

    [Fact]
    public void AudioLimitsOptions_Validate_RejectsInvalidValues()
    {
        new AudioLimitsOptions().Validate();

        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { GuestQuotaMegabytes = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxTrackDurationMinutes = -5 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxUploadMegabytes = double.PositiveInfinity }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxConcurrentDownloads = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxQueuedJobs = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxDownloadMegabytes = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { MaxGlobalStorageMegabytes = -10 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { DownloadTimeoutSeconds = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { ProcessingTimeoutSeconds = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { UnreferencedFileTtlMinutes = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new AudioLimitsOptions { StorageCleanupIntervalMinutes = 0 }.Validate());

        var custom = new AudioLimitsOptions { ProcessingTimeoutSeconds = 900, DownloadTimeoutSeconds = 120 };
        Assert.Equal(TimeSpan.FromSeconds(1800), custom.TempFileMaxAge);
        Assert.Equal(TimeSpan.FromSeconds(900), custom.GetTimeout(AudioJobKind.Processing));
        Assert.Equal(TimeSpan.FromSeconds(120), custom.GetTimeout(AudioJobKind.Download));
    }

    [Fact]
    public void EnsureSpaceAvailable_DeletesOldestUnusedFilesAndStopsOnceSpaceFits()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        using var testWs = new TestWorkspace(
            limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 1),
            clock: clock);

        var oldest = testWs.Directory.WriteBytes("oldest-orphan.mp3", new byte[400 * 1024]);
        var middle = testWs.Directory.WriteBytes("middle-orphan.mp3", new byte[400 * 1024]);
        var newest = testWs.Directory.WriteBytes("newest-orphan.mp3", new byte[400 * 1024]);

        var now = clock.GetUtcNow().UtcDateTime;
        File.SetLastWriteTimeUtc(oldest, now - TimeSpan.FromMinutes(30));
        File.SetLastWriteTimeUtc(middle, now - TimeSpan.FromMinutes(20));
        File.SetLastWriteTimeUtc(newest, now - TimeSpan.FromMinutes(10));

        // 1200 KB used + 350 KB incoming = 1550 KB > 1024 KB -> needs 526 KB freed.
        // Deletes oldest (400 KB) + middle (400 KB) = 800 KB, and preserves newest (400 KB).
        testWs.Workspace.EnsureSpaceAvailable(350 * 1024);

        Assert.False(File.Exists(oldest));
        Assert.False(File.Exists(middle));
        Assert.True(File.Exists(newest));
    }

    [Fact]
    public void AudioSizeEstimator_RejectsWavExceedingRiffCeiling()
    {
        var oversizedBytes = AudioSizeEstimator.MaxSafeWavBytes + 1;

        Assert.Throws<AudioLimitExceededException>(() =>
            AudioSizeEstimator.EnsureWavSizeAllowed(oversizedBytes, AudioOutputFormat.Wav));

        // MP3 has no 4 GiB RIFF header limit.
        AudioSizeEstimator.EnsureWavSizeAllowed(oversizedBytes, AudioOutputFormat.Mp3);
        AudioSizeEstimator.EnsureWavSizeAllowed(AudioSizeEstimator.MaxSafeWavBytes, AudioOutputFormat.Wav);
    }

    [Fact]
    public void DeleteUnusedFiles_RemovesStaleOrphansButKeepsReferencedReservedAndActiveParts()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 1;
            o.UnreferencedFileTtlMinutes = 60;
            o.DownloadTimeoutSeconds = 300;
        });
        using var testWs = new TestWorkspace(limits: limits, clock: clock);

        var referencedPath = testWs.AddWaveTrack("referenced.wav", seconds: 0.5).FilePath;

        var reservedName = testWs.Workspace.ReserveUniqueFileName("reserved", null, ".wav");
        var reservedPath = testWs.Directory.WriteBytes(reservedName + ".wav", new byte[4096]);
        var staleOrphanPath = testWs.Directory.WriteBytes("stale-orphan.mp3", new byte[8192]);
        var freshOrphanPath = testWs.Directory.WriteBytes("fresh-orphan.mp3", new byte[8192]);
        var activePartPath = testWs.Directory.WriteBytes("video.mp3.part", new byte[4096]);

        var oldTime = clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(2);
        var recentTime = clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(2);
        File.SetLastWriteTimeUtc(referencedPath, oldTime);
        File.SetLastWriteTimeUtc(reservedPath, oldTime);
        File.SetLastWriteTimeUtc(staleOrphanPath, oldTime);
        File.SetLastWriteTimeUtc(freshOrphanPath, recentTime);
        File.SetLastWriteTimeUtc(activePartPath, recentTime);

        var cleaned = testWs.Workspace.DeleteUnusedFiles(limits.UnreferencedFileTtl);

        Assert.Equal(1, cleaned.FilesRemoved);
        Assert.Equal(8192, cleaned.BytesFreed);
        Assert.False(File.Exists(staleOrphanPath));
        Assert.True(File.Exists(referencedPath));
        Assert.True(File.Exists(reservedPath));
        Assert.True(File.Exists(freshOrphanPath));
        Assert.True(File.Exists(activePartPath));

        testWs.Workspace.ReleaseReservedPaths(reservedPath);
    }

    [Fact]
    public void GlobalStorageCap_RejectsWritesWhenCombinedWorkspaceUsageExceedsLimit()
    {
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 2;
            o.MaxGlobalStorageMegabytes = 1;
        });
        using var manager = new TestWorkspaceManager(limits: limits);

        var wsA = manager.CreateGuestWorkspace(out _);
        var wsB = manager.CreateGuestWorkspace(out _);
        Directory.CreateDirectory(wsA.RootPath);
        var trackA = Path.Combine(wsA.RootPath, "a.mp3");
        File.WriteAllBytes(trackA, new byte[900 * 1024]);
        wsA.AudioService.AddAudio(AudioFile.Init(trackA, wsA.RootPath));

        var ex = Assert.Throws<AudioLimitExceededException>(() => wsB.EnsureSpaceAvailable(300 * 1024));
        Assert.Contains("temporary audio storage is full", ex.UserMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunJobAsync_EnforcesConfiguredTimeout()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.ProcessingTimeoutSeconds = 1));

        var ex = await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            testWs.Workspace.RunJobAsync(
                AudioJobKind.Processing,
                async ct =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return true;
                },
                TestContext.Current.CancellationToken));

        Assert.Contains("timed out", ex.UserMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AudioSizeEstimator_UsesExplicitSampleRateAndChannelsForWav()
    {
        var duration = TimeSpan.FromSeconds(10);

        var defaultStereo48k = AudioSizeEstimator.EstimateBytes(duration, AudioOutputFormat.Wav);
        var surround96k = AudioSizeEstimator.EstimateBytes(
            duration,
            AudioOutputFormat.Wav,
            sampleRate: 96_000,
            channels: 6);

        Assert.Equal(10L * 48_000 * 2 * 2 + 44, defaultStereo48k);
        Assert.Equal(10L * 96_000 * 6 * 2 + 44, surround96k);
    }

    [Fact]
    public void ReserveSpace_PreventsConcurrentWritesFromExceedingQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 1));

        using var first = testWs.Workspace.ReserveSpace(700 * 1024);
        Assert.Equal(1024 * 1024, first.RemainingBytes);

        Assert.Throws<AudioLimitExceededException>(() => testWs.Workspace.ReserveSpace(400 * 1024));

        first.Dispose();

        using var second = testWs.Workspace.ReserveSpace(400 * 1024);
        Assert.Equal(1024 * 1024, second.RemainingBytes);
    }

    [Fact]
    public async Task Upload_RejectsUnreadableAudioAndDeletesFile()
    {
        using var testWs = new TestWorkspace();
        var uploads = new AudioUploadService(testWs.Workspace);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            uploads.ReadAsync(FakeBrowserFile.FromBytes("corrupt.wav", 128, "audio/wav"), TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
    }

    [Fact]
    public async Task Upload_NonMp3Wav_RejectsTooLongTrackBeforeQueueingConversion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scheduler = new AudioJobScheduler(new AudioLimitsOptions
        {
            MaxConcurrentProcessingJobs = 1,
            MaxQueuedJobs = 0
        });
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.RunAsync(WorkspaceKey.CreateGuest(), AudioJobKind.Processing, _ => gate.Task, cancellationToken: ct);

        try
        {
            using var testWs = new TestWorkspace(
                limits: TestOptions.AudioLimits(o => o.MaxTrackDurationMinutes = 0.01),
                jobScheduler: scheduler);
            var uploads = new AudioUploadService(testWs.Workspace);

            var ex = await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
                uploads.ReadAsync(FakeBrowserFile.FromAiff("long.aiff", seconds: 1.5), ct));

            Assert.Contains("min", ex.Message, StringComparison.Ordinal);
            Assert.Empty(testWs.Files);
        }
        finally
        {
            gate.SetResult(true);
            await blocker;
        }
    }

    [Fact]
    public async Task Cutter_AllowsShortClipOfLongerTrackWithinQuotaAndFiresStorageChanged()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.7));
        var storageNotifications = 0;
        testWs.Workspace.StorageChanged += () => Interlocked.Increment(ref storageNotifications);

        var source = testWs.AddWaveTrack("source.wav", seconds: 3.0, populateDuration: true);
        var cutter = new CutterService(testWs.Workspace);

        var cut = await cutter.CutAsync(source, AudioFileBuilder.WavCut(0.5, 1.0), ct);

        Assert.True(File.Exists(cut.FilePath));
        Assert.InRange(cut.Duration.TotalSeconds, 0.4, 0.6);
        Assert.True(storageNotifications >= 1);

        var beforeDelete = storageNotifications;
        Assert.True(await cutter.DeleteCutAsync(cut, ct));
        Assert.True(storageNotifications > beforeDelete);
    }

    [Fact]
    public async Task Cutter_RejectsCutExceedingQuotaWithoutLeavingFileBehind()
    {
        var ct = TestContext.Current.CancellationToken;
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 0.30));
        var source = testWs.AddWaveTrack("source.wav", seconds: 1.5, populateDuration: true);
        var cutter = new CutterService(testWs.Workspace);

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            cutter.CutAsync(source, AudioFileBuilder.WavCut(0.0, 1.0), ct));

        Assert.Single(testWs.Files);
    }

    [Fact]
    public async Task LoadAudio_DeletesDownloadedFileWhenActualSizeExceedsQuota()
    {
        // Quota 12 MB with MaxDownloadMegabytes 10 MB so the pre-check passes, then the
        // downloader writes a 13 MB file that triggers post-download quota cleanup.
        using var testWs = new TestWorkspace(
            limits: TestOptions.AudioLimits(o =>
            {
                o.GuestQuotaMegabytes = 12;
                o.MaxDownloadMegabytes = 10;
            }),
            downloader: FakeYoutubeDownloader.WithOversizedDownload(13 * 1024 * 1024));

        await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            testWs.AudioService.LoadAudio("dQw4w9WgXcQ", TestContext.Current.CancellationToken));

        Assert.Empty(testWs.Files);
        Assert.Empty(testWs.AudioService.GetList());
        Assert.Empty(testWs.Workspace.GetReservedPaths());
    }
}

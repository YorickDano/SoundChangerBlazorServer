using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class WorkspaceStorageTests
{
    [Fact]
    public void EnsureSpaceAvailable_ThrowsWhenWriteWouldExceedGuestQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 1));
        testWs.AddMp3StubTrack("existing.mp3", sizeBytes: 600 * 1024);

        Assert.Equal(600 * 1024, testWs.UserWorkspace.GetUsedBytes());
        testWs.UserWorkspace.EnsureSpaceAvailable(300 * 1024);

        var ex = Assert.Throws<AudioLimitExceededException>(() => testWs.UserWorkspace.EnsureSpaceAvailable(500 * 1024));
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

        Assert.Equal(1L * 1024 * 1024, guest.UserWorkspace.QuotaBytes);
        Assert.Equal(3L * 1024 * 1024, user.UserWorkspace.QuotaBytes);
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
        testWs.UserWorkspace.EnsureSpaceAvailable(350 * 1024);

        Assert.False(File.Exists(oldest));
        Assert.False(File.Exists(middle));
        Assert.True(File.Exists(newest));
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

        var referencedPath = testWs.AddWaveTrack("referenced.wav", seconds: 0.5).FullPath;

        var reservedName = testWs.UserWorkspace.ReserveUniqueFileName("reserved", null, ".wav");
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

        var cleaned = testWs.UserWorkspace.DeleteUnusedFiles(limits.UnreferencedFileTtl);

        Assert.Equal(1, cleaned.FilesRemoved);
        Assert.Equal(8192, cleaned.BytesFreed);
        Assert.False(File.Exists(staleOrphanPath));
        Assert.True(File.Exists(referencedPath));
        Assert.True(File.Exists(reservedPath));
        Assert.True(File.Exists(freshOrphanPath));
        Assert.True(File.Exists(activePartPath));

        testWs.UserWorkspace.ReleaseReservedPaths(reservedPath);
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
        wsA.AudioService.AddTrack(AudioFile.FromFilePath(trackA, wsA.RootPath));

        var ex = Assert.Throws<AudioLimitExceededException>(() => wsB.EnsureSpaceAvailable(300 * 1024));
        Assert.Contains("temporary audio storage is full", ex.UserMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunJobAsync_EnforcesConfiguredTimeout()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.ProcessingTimeoutSeconds = 1));

        var ex = await Assert.ThrowsAsync<AudioLimitExceededException>(() =>
            testWs.UserWorkspace.RunJobAsync(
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
    public void ReserveSpace_PreventsConcurrentWritesFromExceedingQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 1));

        using var first = testWs.UserWorkspace.ReserveSpace(700 * 1024);
        Assert.Equal(1024 * 1024, first.RemainingBytes);

        Assert.Throws<AudioLimitExceededException>(() => testWs.UserWorkspace.ReserveSpace(400 * 1024));

        first.Dispose();

        using var second = testWs.UserWorkspace.ReserveSpace(400 * 1024);
        Assert.Equal(1024 * 1024, second.RemainingBytes);
    }

    [Fact]
    public void EnsureSpaceAvailable_AndReserveSpace_RejectWhenHostFreeDiskSpaceIsInsufficient()
    {
        using var dir = new TestDirectory();
        var storage = new WorkspaceStorage(
            dir.RootPath,
            quotaBytes: 100 * 1024 * 1024,
            new AudioLimitsOptions(),
            TestClock.Create(),
            static () => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ensureGlobalCapacity: null,
            getAvailableFreeSpace: static _ => 4096);

        Assert.Throws<AudioLimitExceededException>(() => storage.EnsureSpaceAvailable(8192));
        Assert.Throws<AudioLimitExceededException>(() => storage.ReserveSpace(8192));

        // Reservation must have rolled back on disk-full rejection.
        Assert.Equal(0, storage.CachedCommittedBytes);

        // Smaller write that fits in available free disk space succeeds.
        using var reservation = storage.ReserveSpace(2048);
        Assert.Equal(2048, storage.CachedCommittedBytes);
    }
}

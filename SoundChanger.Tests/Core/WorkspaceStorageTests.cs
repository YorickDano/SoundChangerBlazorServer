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

        var ex = Assert.Throws<UserFacingException>(() => testWs.UserWorkspace.EnsureSpaceAvailable(500 * 1024));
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
    public void DeleteUnusedFiles_RemovesStaleOrphansButKeepsReferencedReservedAndFreshFiles()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 1;
            o.UnreferencedFileTtlMinutes = 60;
            o.DownloadTimeoutSeconds = 10800;
        });
        using var testWs = new TestWorkspace(limits: limits, clock: clock);

        var referencedPath = testWs.AddWaveTrack("referenced.wav", seconds: 0.5).FullPath;

        var (reservedName, reservedHandle) = testWs.UserWorkspace.ReserveUniqueFileName("reserved", ".wav");
        var reservedPath = testWs.Directory.WriteBytes(reservedName + ".wav", new byte[4096]);
        var staleOrphanPath = testWs.Directory.WriteBytes("stale-orphan.mp3", new byte[8192]);
        var freshOrphanPath = testWs.Directory.WriteBytes("fresh-orphan.mp3", new byte[8192]);
        var activePartPath = testWs.Directory.WriteBytes("video.mp3.part", new byte[4096]);

        var stalePart = testWs.Directory.WriteBytes("old.part", new byte[128]);
        var oldTime = clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(2);
        File.SetLastWriteTimeUtc(stalePart, oldTime);
        var recentTime = clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(2);
        File.SetLastWriteTimeUtc(referencedPath, oldTime);
        File.SetLastWriteTimeUtc(reservedPath, oldTime);
        File.SetLastWriteTimeUtc(staleOrphanPath, oldTime);
        File.SetLastWriteTimeUtc(freshOrphanPath, recentTime);
        File.SetLastWriteTimeUtc(activePartPath, recentTime);

        var cleaned = testWs.UserWorkspace.DeleteUnusedFiles(limits.UnreferencedFileTtl);

        Assert.Equal(2, cleaned.FilesRemoved);
        Assert.Equal(8192 + 128, cleaned.BytesFreed);
        Assert.False(File.Exists(stalePart));
        Assert.False(File.Exists(staleOrphanPath));
        Assert.True(File.Exists(referencedPath));
        Assert.True(File.Exists(reservedPath));
        Assert.True(File.Exists(freshOrphanPath));
        Assert.True(File.Exists(activePartPath));

        reservedHandle.Dispose();
    }

    [Fact]
    public void GlobalStorageCap_RejectsWritesWhenCombinedWorkspaceUsageExceedsLimit()
    {
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 2;
            o.MaxGlobalStorageMegabytes = 1;
            o.MaxGuestStoragePercent = 100;
            o.MaxUserStoragePercent = 100;
        });
        using var manager = new TestWorkspaceManager(limits: limits);

        var wsA = manager.CreateGuestWorkspace(out _);
        wsA.OnTabOpened();
        var wsB = manager.CreateGuestWorkspace(out _);
        Directory.CreateDirectory(wsA.RootPath);
        var trackA = Path.Combine(wsA.RootPath, "a.mp3");
        File.WriteAllBytes(trackA, new byte[900 * 1024]);
        wsA.AudioService.AddTrack(AudioFile.FromFilePath(trackA, wsA.RootPath));

        var ex = Assert.Throws<UserFacingException>(() => wsB.EnsureSpaceAvailable(300 * 1024));
        Assert.Contains("temporary audio storage is full", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GlobalStorageCap_EvictsOldestIdleGuestWorkspaceFirst()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 2;
            o.MaxGlobalStorageMegabytes = 1;
            o.MaxGuestStoragePercent = 100;
            o.MaxUserStoragePercent = 100;
        });
        using var manager = new TestWorkspaceManager(clock: clock, limits: limits);

        var oldestIdle = manager.CreateGuestWorkspace(out var oldestKey);
        Directory.CreateDirectory(oldestIdle.RootPath);
        var trackOld = Path.Combine(oldestIdle.RootPath, "old.mp3");
        File.WriteAllBytes(trackOld, new byte[600 * 1024]);
        oldestIdle.AudioService.AddTrack(AudioFile.FromFilePath(trackOld, oldestIdle.RootPath));

        clock.Advance(TimeSpan.FromMinutes(10));
        var newerIdle = manager.CreateGuestWorkspace(out var newerKey);
        Directory.CreateDirectory(newerIdle.RootPath);
        var trackNew = Path.Combine(newerIdle.RootPath, "new.mp3");
        File.WriteAllBytes(trackNew, new byte[300 * 1024]);
        newerIdle.AudioService.AddTrack(AudioFile.FromFilePath(trackNew, newerIdle.RootPath));

        var requester = manager.CreateGuestWorkspace(out _);
        requester.EnsureSpaceAvailable(400 * 1024);

        Assert.False(manager.Instance.TryGet(oldestKey, out _));
        Assert.False(Directory.Exists(oldestIdle.RootPath));
        Assert.True(manager.Instance.TryGet(newerKey, out _));
    }

    [Fact]
    public void GlobalStorageCap_EvictsExpiredActiveGuestWhenNoIdleGuestsAvailable()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 2;
            o.MaxGlobalStorageMegabytes = 1;
            o.MaxGuestStoragePercent = 100;
            o.MaxUserStoragePercent = 100;
            o.GuestMaxLifetimeMinutes = 360;
        });
        using var manager = new TestWorkspaceManager(clock: clock, limits: limits);

        var expiredActive = manager.CreateGuestWorkspace(out var expiredKey);
        expiredActive.OnTabOpened();
        Directory.CreateDirectory(expiredActive.RootPath);
        var track = Path.Combine(expiredActive.RootPath, "old.mp3");
        File.WriteAllBytes(track, new byte[800 * 1024]);
        expiredActive.AudioService.AddTrack(AudioFile.FromFilePath(track, expiredActive.RootPath));

        clock.Advance(TimeSpan.FromHours(7));

        var requester = manager.CreateGuestWorkspace(out _);
        requester.EnsureSpaceAvailable(400 * 1024);

        Assert.False(manager.Instance.TryGet(expiredKey, out _));
        Assert.False(Directory.Exists(expiredActive.RootPath));
    }

    [Fact]
    public void UserBudget_ImpossibleRequestDoesNotEvictIdleAccounts()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var idle = manager.CreateUserWorkspace("google:idle", out var idleKey);
        var other = manager.CreateUserWorkspace("google:other", out _);
        var file = manager.AddTextFile(idle, "stay.mp3", "keep");
        Assert.Throws<UserFacingException>(() => other.EnsureSpaceAvailable(900 * 1024));
        Assert.Throws<UserFacingException>(() => other.ReserveWrite(900 * 1024));
        manager.AddTextFile(other, "existing.mp3", new string('a', 500 * 1024));
        Assert.Throws<UserFacingException>(() => other.ReserveWrite(400 * 1024));
        Assert.True(manager.Instance.TryGet(idleKey, out _));
        Assert.True(File.Exists(file.FullPath));
    }

    [Fact]
    public void UserBudget_Exceeded_ThrowsForUser_GuestWriteStillFits()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var user = manager.CreateUserWorkspace("google:first", out _);
        var other = manager.CreateUserWorkspace("google:second", out _);
        var guest = manager.CreateGuestWorkspace(out _);
        using var reserved = user.ReserveWrite(750 * 1024);
        Assert.Throws<UserFacingException>(() => other.EnsureSpaceAvailable(150 * 1024));
        guest.EnsureSpaceAvailable(150 * 1024);
    }

    [Fact]
    public void GlobalPressure_EvictsIdleUserAfterGuests_KeepsUserWithTab_NeverEvictsRequester()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var idle = manager.CreateUserWorkspace("google:idle", out var idleKey);
        var active = manager.CreateUserWorkspace("google:active", out var activeKey);
        active.OnTabOpened();
        var requester = manager.CreateGuestWorkspace(out var requesterKey);
        foreach (var ws in new[] { guest, idle, active })
        {
            manager.AddTextFile(ws, "source.wav", new string('a', 280 * 1024));
        }
        requester.EnsureSpaceAvailable(200 * 1024);
        Assert.False(manager.Instance.TryGet(guestKey, out _));
        Assert.True(manager.Instance.TryGet(idleKey, out _));
        requester.EnsureSpaceAvailable(500 * 1024);
        Assert.False(manager.Instance.TryGet(idleKey, out _));
        Assert.True(manager.Instance.TryGet(activeKey, out _));
        Assert.True(manager.Instance.TryGet(requesterKey, out _));
    }

    [Fact]
    public void GlobalStorageCap_KeepsSignedInUserWorkspaceWithOpenTab()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 2;
            o.UserQuotaMegabytes = 2;
            o.MaxGlobalStorageMegabytes = 1;
            o.MaxGuestStoragePercent = 100;
            o.MaxUserStoragePercent = 100;
        });
        using var manager = new TestWorkspaceManager(clock: clock, limits: limits);

        var userWs = manager.CreateUserWorkspace("google:keep", out var userKey);
        userWs.OnTabOpened();
        Directory.CreateDirectory(userWs.RootPath);
        var track = Path.Combine(userWs.RootPath, "user.mp3");
        File.WriteAllBytes(track, new byte[900 * 1024]);
        userWs.AudioService.AddTrack(AudioFile.FromFilePath(track, userWs.RootPath));

        clock.Advance(TimeSpan.FromHours(12));

        var guestWs = manager.CreateGuestWorkspace(out _);
        Assert.Throws<UserFacingException>(() => guestWs.EnsureSpaceAvailable(300 * 1024));
        Assert.True(manager.Instance.TryGet(userKey, out _));
        Assert.True(File.Exists(track));
    }

    [Fact]
    public void GuestStorageBudget_CapsTotalGuestBytesWhileAllowingSignedInUserWrites()
    {
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 2;
            o.UserQuotaMegabytes = 2;
            o.MaxGlobalStorageMegabytes = 2;
            o.MaxGuestStoragePercent = 50; // 1 MB for guests, 2 MB global
        });
        using var manager = new TestWorkspaceManager(limits: limits);

        var activeGuest = manager.CreateGuestWorkspace(out _);
        activeGuest.OnTabOpened();
        Directory.CreateDirectory(activeGuest.RootPath);
        var guestTrack = Path.Combine(activeGuest.RootPath, "g.mp3");
        File.WriteAllBytes(guestTrack, new byte[800 * 1024]);
        activeGuest.AudioService.AddTrack(AudioFile.FromFilePath(guestTrack, activeGuest.RootPath));

        var secondGuest = manager.CreateGuestWorkspace(out _);
        Assert.Throws<UserFacingException>(() => secondGuest.EnsureSpaceAvailable(400 * 1024));

        // Signed-in users can still use the remaining global capacity reserved beyond the guest share.
        var userWs = manager.CreateUserWorkspace("google:alice", out _);
        userWs.EnsureSpaceAvailable(900 * 1024);
    }

    [Fact]
    public async Task RunJobAsync_EnforcesConfiguredTimeout()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.ProcessingTimeoutSeconds = 1));

        var ex = await Assert.ThrowsAsync<UserFacingException>(() =>
            testWs.UserWorkspace.RunJobAsync(
                AudioJobKind.Processing,
                async ct =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return true;
                },
                TestContext.Current.CancellationToken));

        Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReserveWrite_PreventsConcurrentWritesFromExceedingQuotaAndSupportsReleaseBytes()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 1));
        var protectedPath = Path.Combine(testWs.RootPath, "active.wav");

        using var first = testWs.UserWorkspace.ReserveWrite(700 * 1024, protectedPath);
        Assert.Equal(1024 * 1024, first.RemainingBytes);
        Assert.True(testWs.UserWorkspace.IsPathReserved(protectedPath));

        Assert.Throws<UserFacingException>(() => testWs.UserWorkspace.ReserveWrite(400 * 1024));

        // ReleaseBytes frees byte quota while keeping path reservation active until Dispose.
        first.ReleaseBytes();
        Assert.True(testWs.UserWorkspace.IsPathReserved(protectedPath));

        using var second = testWs.UserWorkspace.ReserveWrite(400 * 1024);
        Assert.Equal(1024 * 1024, second.RemainingBytes);

        first.Dispose();
        Assert.False(testWs.UserWorkspace.IsPathReserved(protectedPath));
    }

    [Fact]
    public void HostFreeSpace_ProbesStorageRoot()
    {
        string? probed = null;
        using var manager = new TestWorkspaceManager(availableFreeSpace: path =>
        {
            probed = path;
            return null;
        });
        using var reservation = manager.CreateGuestWorkspace(out _).ReserveWrite(1);
        Assert.Equal(manager.Directory.RootPath, probed);
    }

    [Fact]
    public void HostFreeSpace_SubtractsAllReservationsAndMargin()
    {
        using var manager = new TestWorkspaceManager(
            limits: new() { MinFreeDiskMegabytes = 0.25 },
            availableFreeSpace: _ => 1024 * 1024);
        var guest = manager.CreateGuestWorkspace(out _);
        var user = (UserWorkspace)manager.CreateUserWorkspace("google:one", out _);
        using var first = guest.ReserveWrite(500 * 1024);
        var path = Path.Combine(user.RootPath, "rejected.wav");
        var ex = Assert.Throws<UserFacingException>(() => user.ReserveWrite(400 * 1024, path));
        Assert.Contains("storage is full", ex.Message);
        Assert.Equal(0, user.ReservedBytes);
        Assert.False(user.HasReservedPaths);
        using var exact = user.ReserveWrite(268 * 1024);
    }

    [Fact]
    public void DeleteUnusedFiles_ProtectsAllFilesUnderReservedDirectoryPrefix()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var testWs = new TestWorkspace(clock: clock);
        var stagingDir = Path.Combine(testWs.RootPath, ".dl", "job-1");
        Directory.CreateDirectory(stagingDir);

        var webm = Path.Combine(stagingDir, "vid.webm");
        var tempMp3 = Path.Combine(stagingDir, "vid.temp.mp3");
        File.WriteAllBytes(webm, new byte[4096]);
        File.WriteAllBytes(tempMp3, new byte[4096]);
        var oldTime = clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(10);
        File.SetLastWriteTimeUtc(webm, oldTime);
        File.SetLastWriteTimeUtc(tempMp3, oldTime);

        var reservation = testWs.UserWorkspace.ReserveWrite(0, stagingDir);
        var whileReserved = testWs.UserWorkspace.DeleteUnusedFiles(minAge: TimeSpan.Zero);
        Assert.Equal(0, whileReserved.FilesRemoved);
        Assert.True(File.Exists(webm));
        Assert.True(File.Exists(tempMp3));

        reservation.Dispose();
        var afterRelease = testWs.UserWorkspace.DeleteUnusedFiles(minAge: TimeSpan.Zero);
        Assert.Equal(2, afterRelease.FilesRemoved);
        Assert.False(File.Exists(webm));
        Assert.False(File.Exists(tempMp3));
        Assert.False(Directory.Exists(stagingDir));
    }

    [Fact]
    public void GuestStorageBudget_AccountsForInFlightReservationsAcrossGuests()
    {
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 2;
            o.MaxGlobalStorageMegabytes = 2;
            o.MaxGuestStoragePercent = 50; // 1 MB guest budget
        });
        using var manager = new TestWorkspaceManager(limits: limits);

        var guestA = manager.CreateGuestWorkspace(out _);
        guestA.OnTabOpened();
        var guestB = manager.CreateGuestWorkspace(out _);
        guestB.OnTabOpened();

        // Guest A holds an in-flight 700 KB reservation with 0 bytes written to disk yet.
        using var resA = guestA.ReserveWrite(700 * 1024);

        // Guest B's 500 KB reservation would push combined guest reservations to 1200 KB > 1024 KB.
        Assert.Throws<UserFacingException>(() => guestB.ReserveWrite(500 * 1024));

        // After Guest A releases its reservation, Guest B succeeds.
        resA.Dispose();
        using var resB = guestB.ReserveWrite(500 * 1024);
    }

    [Fact]
    public void GetUsedBytes_IncludesHiddenDotStagingDirectory()
    {
        using var testWs = new TestWorkspace();
        var stagingRoot = Path.Combine(testWs.RootPath, UserWorkspace.StagingFolderName);
        var stagingDir = Path.Combine(stagingRoot, "run1");
        Directory.CreateDirectory(stagingDir);

        // Simulate Linux dot-directory Hidden attribute on Windows as well.
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(stagingRoot, File.GetAttributes(stagingRoot) | FileAttributes.Hidden);
        }

        var stagedFile = Path.Combine(stagingDir, "out.wav");
        File.WriteAllBytes(stagedFile, new byte[12 * 1024]);

        Assert.Equal(12 * 1024, testWs.UserWorkspace.GetUsedBytes());
    }
}

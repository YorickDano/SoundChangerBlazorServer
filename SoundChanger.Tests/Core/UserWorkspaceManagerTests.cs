using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class UserWorkspaceManagerTests
{
    [Fact]
    public void GetOrCreate_IsolatesDifferentKeysAndSharesSameKey()
    {
        using var workspaces = new TestWorkspaceManager();
        var keyA = WorkspaceKey.CreateGuest();
        var keyB = WorkspaceKey.CreateGuest();

        var wsA1 = workspaces.Instance.GetOrCreate(keyA);
        var wsA2 = workspaces.Instance.GetOrCreate(keyA);
        var wsB = workspaces.Instance.GetOrCreate(keyB);

        Assert.Same(wsA1, wsA2);
        Assert.Same(wsA1.AudioService, wsA2.AudioService);
        Assert.NotSame(wsA1, wsB);
        Assert.NotSame(wsA1.AudioService, wsB.AudioService);
        Assert.NotEqual(wsA1.RootPath, wsB.RootPath);

        // Lazy directory creation: merely getting a workspace does not create folders on disk.
        Assert.False(Directory.Exists(wsA1.RootPath));
    }

    [Fact]
    public async Task RemoveInactiveWorkspacesAsync_SkipsActiveTabsAndDeletesIdleDirectories()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var workspaces = new TestWorkspaceManager(clock);

        var idleWs = workspaces.CreateGuestWorkspace(out var idleGuestKey);
        var activeWs = workspaces.CreateGuestWorkspace(out var activeGuestKey);
        activeWs.OnTabOpened();

        workspaces.AddTextFile(idleWs, "track.wav", "idle");
        workspaces.AddTextFile(activeWs, "active.wav", "active");

        clock.Advance(TimeSpan.FromHours(3));

        var removed = await workspaces.Instance.RemoveInactiveWorkspacesAsync(
            TimeSpan.FromHours(2),
            TimeSpan.FromHours(12),
            TestContext.Current.CancellationToken);

        Assert.Equal(1, removed);
        Assert.False(workspaces.Instance.TryGet(idleGuestKey, out _));
        Assert.False(Directory.Exists(idleWs.RootPath));

        Assert.True(workspaces.Instance.TryGet(activeGuestKey, out _));
        Assert.True(Directory.Exists(activeWs.RootPath));
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_MovesFilesIntoUserWorkspaceAndDeletesGuestDir()
    {
        using var workspaces = new TestWorkspaceManager();
        var guestWs = workspaces.CreateGuestWorkspace(out var guestKey);
        var userKey = WorkspaceKey.ForUser("google:alice");
        workspaces.AddWaveTrack(guestWs, "song.wav", seconds: 1.0);

        await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, TestContext.Current.CancellationToken);

        Assert.False(workspaces.Instance.TryGet(guestKey, out _));
        Assert.True(workspaces.Instance.IsGuestKeyRevoked(guestKey));
        Assert.False(Directory.Exists(guestWs.RootPath));

        var userWs = workspaces.Instance.GetOrCreate(userKey);
        var adopted = Assert.Single(userWs.AudioService.GetTracks());
        Assert.Equal("song", adopted.FileNameWithoutExtension);
        Assert.Equal(userWs.RootPath, adopted.DirectoryPath);
        Assert.True(File.Exists(adopted.FullPath));
        Assert.Equal("/media/song.wav", adopted.AudioUrl);
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_ResolvesFilenameCollisionsWithoutOverwritingUserTrack()
    {
        using var workspaces = new TestWorkspaceManager();
        var userWs = workspaces.CreateUserWorkspace("google:bob", out var userKey);
        var guestWs = workspaces.CreateGuestWorkspace(out var guestKey);

        var existing = workspaces.AddTextFile(userWs, "song.mp3", "user-original");
        workspaces.AddTextFile(guestWs, "song.mp3", "guest-upload");

        await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, TestContext.Current.CancellationToken);

        var files = userWs.AudioService.GetTracks();
        Assert.Equal(2, files.Count);
        Assert.Equal("user-original", File.ReadAllText(existing.FullPath));
        var renamedPath = Path.Combine(userWs.RootPath, "song_2.mp3");
        Assert.True(File.Exists(renamedPath));
        Assert.Equal("guest-upload", File.ReadAllText(renamedPath));
        Assert.False(Directory.Exists(guestWs.RootPath));
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_MigratesReadSharedStreamingFileWithoutDataLoss()
    {
        using var workspaces = new TestWorkspaceManager();
        var guestWs = workspaces.CreateGuestWorkspace(out var guestKey);
        var userKey = WorkspaceKey.ForUser("google:streamer");
        var guestTrack = workspaces.AddTextFile(guestWs, "playing.mp3", "streaming-audio");

        // Hold an open read-shared handle to simulate active browser playback during sign-in.
        await using (var _ = new FileStream(guestTrack.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, TestContext.Current.CancellationToken);
        }

        var userWs = workspaces.Instance.GetOrCreate(userKey);
        var adopted = Assert.Single(userWs.AudioService.GetTracks());
        Assert.True(File.Exists(adopted.FullPath));
        Assert.Equal("streaming-audio", File.ReadAllText(adopted.FullPath));
    }

    [Fact]
    public async Task DeleteOrphanedDirectoriesAsync_DeletesOnlyValidWorkspaceDirectoriesAndPreservesOthers()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var workspaces = new TestWorkspaceManager(clock);

        var orphanWsDir = Path.Combine(workspaces.Directory.RootPath, WorkspaceKey.CreateGuest());
        Directory.CreateDirectory(orphanWsDir);
        var orphanFile = Path.Combine(orphanWsDir, "stale.wav");
        File.WriteAllText(orphanFile, "stale");
        File.SetLastWriteTimeUtc(orphanFile, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(5));
        Directory.SetLastWriteTimeUtc(orphanWsDir, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(5));

        var keysDir = Path.Combine(workspaces.Directory.RootPath, "DataProtectionKeys");
        Directory.CreateDirectory(keysDir);
        var keyFile = Path.Combine(keysDir, "key.xml");
        File.WriteAllText(keyFile, "<key />");
        File.SetLastWriteTimeUtc(keyFile, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(5));
        Directory.SetLastWriteTimeUtc(keysDir, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(5));

        var deleted = await workspaces.Instance.DeleteOrphanedDirectoriesAsync(
            TimeSpan.FromHours(2),
            TestContext.Current.CancellationToken);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(orphanWsDir));
        Assert.True(Directory.Exists(keysDir));
        Assert.True(File.Exists(keyFile));
    }

    [Fact]
    public async Task RemoveInactiveWorkspacesAsync_EvictsGuestExceedingMaxLifetimeEvenWithActiveTabs()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var limits = SoundChanger.Tests.Testing.Builders.TestOptions.AudioLimits(o => o.GuestMaxLifetimeMinutes = 360);
        using var workspaces = new TestWorkspaceManager(clock, limits: limits);

        var activeGuest = workspaces.CreateGuestWorkspace(out var guestKey);
        activeGuest.OnTabOpened();
        workspaces.AddTextFile(activeGuest, "held.wav", "data");

        var activeUser = workspaces.CreateUserWorkspace("google:stay", out var userKey);
        activeUser.OnTabOpened();
        workspaces.AddTextFile(activeUser, "keep.wav", "data");

        clock.Advance(TimeSpan.FromHours(6));
        activeGuest.MarkActive();

        var removed = await workspaces.Instance.RemoveInactiveWorkspacesAsync(
            TimeSpan.FromHours(2),
            TimeSpan.FromHours(12),
            TestContext.Current.CancellationToken);

        Assert.Equal(1, removed);
        Assert.False(workspaces.Instance.TryGet(guestKey, out _));
        Assert.False(Directory.Exists(activeGuest.RootPath));
        Assert.True(workspaces.Instance.TryGet(userKey, out _));
    }

    [Fact]
    public void GetOrCreate_EnforcesMaxGuestWorkspacesPerIpAndMaxLiveGuestWorkspaces()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var limits = SoundChanger.Tests.Testing.Builders.TestOptions.AudioLimits(o =>
        {
            o.MaxGuestWorkspacesPerIp = 2;
            o.MaxLiveGuestWorkspaces = 3;
        });
        using var workspaces = new TestWorkspaceManager(clock, limits: limits);

        var key1 = WorkspaceKey.CreateGuest();
        var key2 = WorkspaceKey.CreateGuest();
        var ws1 = workspaces.Instance.GetOrCreate(key1, "198.51.100.1");
        ws1.OnTabOpened();
        clock.Advance(TimeSpan.FromMinutes(1));
        var ws2 = workspaces.Instance.GetOrCreate(key2, "198.51.100.1");
        ws2.OnTabOpened();

        // Both workspaces for this IP have active tabs -> third workspace is rejected.
        Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() =>
            workspaces.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "198.51.100.1"));

        // Closing one tab allows eviction of the idle guest so a new one from the same IP succeeds.
        ws1.OnTabClosed();
        var key3 = WorkspaceKey.CreateGuest();
        var ws3 = workspaces.Instance.GetOrCreate(key3, "198.51.100.1");
        ws3.OnTabOpened();
        Assert.False(workspaces.Instance.TryGet(key1, out _));

        // A different IP can occupy the 3rd global slot, then a 4th active guest hits MaxLiveGuestWorkspaces.
        var wsOther = workspaces.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "198.51.100.2");
        wsOther.OnTabOpened();
        Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() =>
            workspaces.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "198.51.100.3"));
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_EnforcesUserQuota_MovesNewestFilesAndDropsRest()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var limits = SoundChanger.Tests.Testing.Builders.TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 5;
            o.UserQuotaMegabytes = 1; // 1024 KB
        });
        using var workspaces = new TestWorkspaceManager(clock, limits: limits);

        var userWs = workspaces.CreateUserWorkspace("google:quota", out var userKey);
        Directory.CreateDirectory(userWs.RootPath);
        var existingPath = Path.Combine(userWs.RootPath, "existing.mp3");
        File.WriteAllBytes(existingPath, new byte[600 * 1024]);
        userWs.AudioService.AddTrack(SoundChanger.Core.Models.AudioFile.FromFilePath(existingPath, userWs.RootPath));

        var guestWs = workspaces.CreateGuestWorkspace(out var guestKey);
        Directory.CreateDirectory(guestWs.RootPath);
        var olderPath = Path.Combine(guestWs.RootPath, "older.mp3");
        File.WriteAllBytes(olderPath, new byte[300 * 1024]);
        File.SetLastWriteTimeUtc(olderPath, clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(10));
        guestWs.AudioService.AddTrack(SoundChanger.Core.Models.AudioFile.FromFilePath(olderPath, guestWs.RootPath));

        var newerPath = Path.Combine(guestWs.RootPath, "newer.mp3");
        File.WriteAllBytes(newerPath, new byte[300 * 1024]);
        File.SetLastWriteTimeUtc(newerPath, clock.GetUtcNow().UtcDateTime);
        guestWs.AudioService.AddTrack(SoundChanger.Core.Models.AudioFile.FromFilePath(newerPath, guestWs.RootPath));

        // User has 424 KB free: newer (300 KB) fits; older (300 KB) does not.
        var adoption = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(
            guestKey,
            userKey,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, adoption.FilesMoved);
        Assert.Equal(1, adoption.FilesDroppedForQuota);
        Assert.Equal(300 * 1024, adoption.BytesDroppedForQuota);
        Assert.False(Directory.Exists(guestWs.RootPath));

        var userTracks = userWs.AudioService.GetTracks();
        Assert.Equal(2, userTracks.Count);
        Assert.Contains(userTracks, t => t.FileNameWithoutExtension == "existing");
        Assert.Contains(userTracks, t => t.FileNameWithoutExtension == "newer");
        Assert.DoesNotContain(userTracks, t => t.FileNameWithoutExtension == "older");
        Assert.True(((UserWorkspace)userWs).GetUsedBytes() <= userWs.QuotaBytes);
    }

    [Fact]
    public void GetOrCreate_CollapsesNullClientIpIntoSharedPerIpLimit()
    {
        var limits = SoundChanger.Tests.Testing.Builders.TestOptions.AudioLimits(o =>
        {
            o.MaxGuestWorkspacesPerIp = 2;
            o.MaxLiveGuestWorkspaces = 10;
        });
        using var workspaces = new TestWorkspaceManager(limits: limits);

        var ws1 = workspaces.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), clientIp: null);
        ws1.OnTabOpened();
        var ws2 = workspaces.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), clientIp: "  ");
        ws2.OnTabOpened();

        Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() =>
            workspaces.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), clientIp: null));
    }

    [Fact]
    public async Task EvictedGuestWorkspace_RejectsSubsequentWritesAndJobsWithoutRecreatingDirectory()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var limits = SoundChanger.Tests.Testing.Builders.TestOptions.AudioLimits(o => o.GuestMaxLifetimeMinutes = 60);
        using var workspaces = new TestWorkspaceManager(clock, limits: limits);

        var activeGuest = workspaces.CreateGuestWorkspace(out _);
        activeGuest.OnTabOpened();
        workspaces.AddTextFile(activeGuest, "held.wav", "data");

        clock.Advance(TimeSpan.FromHours(2));
        var removed = await workspaces.Instance.RemoveInactiveWorkspacesAsync(
            TimeSpan.FromHours(1),
            TimeSpan.FromHours(12),
            TestContext.Current.CancellationToken);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(activeGuest.RootPath));

        // Open circuit still holding the evicted IUserWorkspace reference must not write or run jobs.
        Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() => activeGuest.EnsureSpaceAvailable(1024));
        Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() => activeGuest.ReserveWrite(1024));
        await Assert.ThrowsAsync<SoundChanger.Core.Services.UserFacingException>(() =>
            activeGuest.RunJobAsync(
                SoundChanger.Core.Jobs.AudioJobKind.Processing,
                _ => Task.FromResult(true),
                TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(activeGuest.RootPath));
    }

    [Fact]
    public async Task RemoveInactiveWorkspacesAsync_SkipsWorkspaceWithActiveJobOrReservation()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var limits = SoundChanger.Tests.Testing.Builders.TestOptions.AudioLimits(o => o.GuestMaxLifetimeMinutes = 60);
        using var workspaces = new TestWorkspaceManager(clock, limits: limits);
        var ct = TestContext.Current.CancellationToken;

        var reservedGuest = workspaces.CreateGuestWorkspace(out var reservedKey);
        workspaces.AddTextFile(reservedGuest, "held.wav", "data");
        using var reservation = reservedGuest.ReserveWrite(0, Path.Combine(reservedGuest.RootPath, "inflight.wav"));

        clock.Advance(TimeSpan.FromHours(3));
        var removedWhileReserved = await workspaces.Instance.RemoveInactiveWorkspacesAsync(
            TimeSpan.FromHours(1),
            TimeSpan.FromHours(12),
            ct);

        Assert.Equal(0, removedWhileReserved);
        Assert.True(workspaces.Instance.TryGet(reservedKey, out _));

        reservation.Dispose();
        var removedAfterRelease = await workspaces.Instance.RemoveInactiveWorkspacesAsync(
            TimeSpan.FromHours(1),
            TimeSpan.FromHours(12),
            ct);

        Assert.Equal(1, removedAfterRelease);
        Assert.False(workspaces.Instance.TryGet(reservedKey, out _));
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_SkipsBusyGuest_PurgesTempAndConverted_AndRaisesMoved()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager();

        // Busy guest with active reservation is skipped without closing or deleting.
        var busyGuest = workspaces.CreateGuestWorkspace(out var busyKey);
        workspaces.AddTextFile(busyGuest, "busy.wav", "audio");
        using (busyGuest.ReserveWrite(0, Path.Combine(busyGuest.RootPath, "writing.wav")))
        {
            var skipped = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(
                busyKey,
                WorkspaceKey.ForUser("google:busy-user"),
                ct);
            Assert.Equal(0, skipped.FilesMoved);
            Assert.True(workspaces.Instance.TryGet(busyKey, out _));
        }

        // Idle guest raises Moved, skips .upload/.part/.ytdl, and purges Converted cache entries.
        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        var movedRaised = 0;
        guest.Moved += () => Interlocked.Increment(ref movedRaised);

        var original = workspaces.AddTextFile(guest, "track.wav", "real-audio");
        var convertedPath = Path.Combine(guest.RootPath, "track.mp3");
        File.WriteAllText(convertedPath, "cached-mp3");
        guest.AudioService.AddTrack(SoundChanger.Core.Models.AudioFile.FromFilePath(convertedPath, guest.RootPath) with
        {
            Kind = SoundChanger.Core.Models.AudioFileKind.Converted,
            ParentId = original.Id
        });
        File.WriteAllText(Path.Combine(guest.RootPath, "partial.upload"), "incomplete");
        File.WriteAllText(Path.Combine(guest.RootPath, "video.part"), "incomplete");
        File.WriteAllText(Path.Combine(guest.RootPath, "orphan-unreferenced.mp3"), "orphan");

        var userKey = WorkspaceKey.ForUser("google:clean-user");
        var result = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);

        // Moved notification is deferred until the HTTP sign-in response completes.
        Assert.Equal(0, movedRaised);
        result.NotifyMoved();
        Assert.Equal(1, movedRaised);
        Assert.Equal(1, result.FilesMoved);
        Assert.Equal(0, result.FilesDroppedForQuota);

        var userWs = workspaces.Instance.GetOrCreate(userKey);
        var migrated = Assert.Single(userWs.AudioService.GetTracks());
        Assert.Equal("track", migrated.FileNameWithoutExtension);
        Assert.Equal(".wav", migrated.Extension);
        Assert.False(File.Exists(Path.Combine(userWs.RootPath, "partial.upload")));
        Assert.False(File.Exists(Path.Combine(userWs.RootPath, "track.mp3")));
        Assert.False(File.Exists(Path.Combine(userWs.RootPath, "orphan-unreferenced.mp3")));
    }

    [Fact]
    public void ResolveFilePath_ValidatesContainmentAndMarksWorkspaceActive()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 10, 0, 0, TimeSpan.Zero));
        using var workspaces = new TestWorkspaceManager(clock);
        var ws = workspaces.CreateGuestWorkspace(out var key);
        var track = workspaces.AddTextFile(ws, "song.mp3", "audio");

        clock.Advance(TimeSpan.FromMinutes(10));

        var resolved = workspaces.Instance.ResolveFilePath(key, "song.mp3");
        Assert.Equal(Path.GetFullPath(track.FullPath), resolved);
        Assert.Equal(clock.GetUtcNow(), ((UserWorkspace)ws).LastAccessedUtc);

        Assert.Null(workspaces.Instance.ResolveFilePath(key, "../song.mp3"));
        Assert.Null(workspaces.Instance.ResolveFilePath("invalid-key", "song.mp3"));
        Assert.Null(workspaces.Instance.ResolveFilePath(key, "missing.mp3"));
    }
}

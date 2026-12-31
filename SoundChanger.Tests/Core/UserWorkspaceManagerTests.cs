using Microsoft.Extensions.Logging;
using SoundChanger.Core.Models;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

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
    public void OpenTab_DisposeTwice_ReleasesOnlyItsOwnTab()
    {
        using var manager = new TestWorkspaceManager();
        var ws = manager.CreateGuestWorkspace(out _);
        using var first = ws.OpenTab();
        using var second = ws.OpenTab();

        first.Dispose();
        first.Dispose();

        Assert.Equal(1, ws.ActiveTabs);
    }

    [Fact]
    public async Task GetOrCreate_ParallelCallsForOneGuest_ShareOneWorkspace()
    {
        using var manager = new TestWorkspaceManager();
        var key = WorkspaceKey.CreateGuest();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = Enumerable.Range(0, 32).Select(async _ =>
        {
            await start.Task;
            return manager.Instance.GetOrCreate(key);
        }).ToArray();

        start.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.All(results, ws => Assert.Same(results[0], ws));
    }

    [Fact]
    public async Task GetOrCreate_ParallelGuestsOnSameIp_StayWithinLimit()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGuestWorkspacesPerIp = 3 });
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = Enumerable.Range(0, 32).Select(async _ =>
        {
            await start.Task;
            manager.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "192.0.2.1");
            Assert.InRange(manager.Instance.All.Count, 1, 3);
        }).ToArray();

        start.SetResult();
        await Task.WhenAll(calls);
        Assert.Equal(3, manager.Instance.All.Count);
    }

    [Fact]
    public async Task FullBudget_ConcurrentGuestCreationAndWrite_CompleteWithoutDeadlock()
    {
        using var manager = new TestWorkspaceManager(limits: new()
        {
            MaxLiveGuestWorkspaces = 3, MaxGlobalStorageMegabytes = 1, MaxGuestStoragePercent = 100
        });
        var writer = manager.CreateGuestWorkspace(out _);
        using var tab = writer.OpenTab();
        for (var i = 0; i < 2; i++)
        {
            manager.AddTextFile(manager.CreateGuestWorkspace(out _), "old.wav", new string('x', 512 * 1024));
        }

        var ct = TestContext.Current.CancellationToken;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var create = Task.Run(async () =>
        {
            await start.Task;
            manager.CreateGuestWorkspace(out _);
        }, ct);
        var write = Task.Run(async () =>
        {
            await start.Task;
            writer.ReserveWrite(256 * 1024).Dispose();
        }, ct);

        start.SetResult();
        await Task.WhenAll(create, write).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(writer.IsClosed);
        Assert.Equal(0, writer.ReservedBytes);
    }

    [Fact]
    public async Task Maintenance_BusyGuestSurvivesExpiryUntilJobFinishes()
    {
        using var manager = new TestWorkspaceManager(limits: new() { GuestMaxLifetimeMinutes = 1 });
        var guest = manager.CreateGuestWorkspace(out var key);
        var ct = TestContext.Current.CancellationToken;
        await guest.RunJobAsync(SoundChanger.Core.Jobs.AudioJobKind.Processing, async token =>
        {
            manager.Clock.Advance(TimeSpan.FromMinutes(2));
            var busy = await manager.Instance.RunMaintenanceAsync(token);
            Assert.Equal(0, busy.InactiveWorkspaces);
            Assert.True(manager.Instance.TryGet(key, out _));
            return true;
        }, ct);

        var idle = await manager.Instance.RunMaintenanceAsync(ct);
        Assert.Equal(1, idle.InactiveWorkspaces);
    }

    [Fact]
    public async Task Maintenance_HonorsUserTimeoutAndCancellation()
    {
        using var manager = new TestWorkspaceManager(workspaceOptions: new() { UserIdleTimeoutMinutes = 30 });
        var user = manager.CreateUserWorkspace("google:idle", out _);
        var ct = TestContext.Current.CancellationToken;
        manager.Clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(0, (await manager.Instance.RunMaintenanceAsync(ct)).InactiveWorkspaces);

        manager.Clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.Instance.RunMaintenanceAsync(new CancellationToken(canceled: true)));
        Assert.False(user.IsClosed);
        Assert.Equal(1, (await manager.Instance.RunMaintenanceAsync(ct)).InactiveWorkspaces);
    }

    [Fact]
    public async Task Maintenance_UsesFolderTimeAndKeepsRecentOrphans()
    {
        using var manager = new TestWorkspaceManager();
        var now = manager.Clock.GetUtcNow().UtcDateTime;
        var old = manager.Directory.SubDirectory(WorkspaceKey.CreateGuest());
        var recent = manager.Directory.SubDirectory(WorkspaceKey.CreateGuest());
        var nested = Path.Combine(old, "recent.wav");
        File.WriteAllText(nested, "audio");
        File.SetLastWriteTimeUtc(nested, now);
        Directory.SetLastWriteTimeUtc(old, now.AddHours(-3));
        Directory.SetLastWriteTimeUtc(recent, now.AddMinutes(-10));

        var result = await manager.Instance.RunMaintenanceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, result.OrphanedDirectories);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
    }

    [Fact]
    public async Task Maintenance_FolderFailure_DoesNotSkipUnusedFiles()
    {
        using var manager = new TestWorkspaceManager();
        var folder = manager.Directory.SubDirectory($"{WorkspaceKey.CreateGuest()}.deleting-{Guid.NewGuid():N}");
        var ws = manager.CreateGuestWorkspace(out var key);
        var file = manager.Directory.WriteText(Path.Combine(key, "unused.wav"), "stale");
        File.SetLastWriteTimeUtc(file, manager.Clock.GetUtcNow().UtcDateTime.AddDays(-1));
        manager.Instance.Folders.DeleteDirectory = _ => throw new InvalidOperationException("test failure");

        var result = await manager.Instance.RunMaintenanceAsync(TestContext.Current.CancellationToken);

        Assert.True(Directory.Exists(folder));
        Assert.False(ws.IsClosed);
        Assert.False(File.Exists(file));
        Assert.Equal(1, result.UnusedFiles.FilesRemoved);
    }

    [Fact]
    public async Task Maintenance_ConcurrentWrite_KeepsReservedFile()
    {
        using var manager = new TestWorkspaceManager();
        var ws = manager.CreateGuestWorkspace(out _);
        var ct = TestContext.Current.CancellationToken;
        var pending = manager.Directory.SubDirectory($"{WorkspaceKey.CreateGuest()}.deleting-{Guid.NewGuid():N}");
        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        manager.Instance.Folders.DeleteDirectory = path =>
        {
            scanning.SetResult();
            resume.Wait(ct);
            return SoundChanger.Core.Utils.StorageFileHelper.TryDeleteDirectory(path);
        };

        var cleanup = manager.Instance.RunMaintenanceAsync(ct);
        try
        {
            await scanning.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var file = Path.Combine(ws.RootPath, "writing.wav");
            using var write = ws.ReserveWrite(100, file);
            Directory.CreateDirectory(ws.RootPath);
            File.WriteAllText(file, "audio");
            File.SetLastWriteTimeUtc(file, manager.Clock.GetUtcNow().UtcDateTime.AddDays(-1));

            resume.Set();
            await cleanup;
            Assert.True(File.Exists(file));
            Assert.False(Directory.Exists(pending));
        }
        finally
        {
            resume.Set();
            await cleanup;
        }
    }

    [Fact]
    public async Task Maintenance_SkipsActiveTabsAndDeletesIdleDirectories()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var workspaces = new TestWorkspaceManager(clock);

        var idleWs = workspaces.CreateGuestWorkspace(out var idleGuestKey);
        var activeWs = workspaces.CreateGuestWorkspace(out var activeGuestKey);
        using var activeWsTab = activeWs.OpenTab();

        workspaces.AddTextFile(idleWs, "track.wav", "idle");
        workspaces.AddTextFile(activeWs, "active.wav", "active");

        clock.Advance(TimeSpan.FromHours(3));

        var removed = (await workspaces.Instance.RunMaintenanceAsync(TestContext.Current.CancellationToken)).InactiveWorkspaces;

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
        var clock = TestClock.Create();
        using var workspaces = new TestWorkspaceManager(clock);
        var guestWs = workspaces.CreateGuestWorkspace(out var guestKey);
        var userKey = WorkspaceKey.ForUser("google:streamer");
        var guestTrack = workspaces.AddTextFile(guestWs, "playing.mp3", "streaming-audio");

        GuestAdoptionResult result;
        // Hold an open read-shared handle to simulate active browser playback during sign-in.
        await using (var _ = new FileStream(guestTrack.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, TestContext.Current.CancellationToken);
        }

        // On Windows, Directory.Move fails while a file inside the directory is open, so adoption
        // defers cleanly and completes once the handle closes instead of reading an unprotected live dir.
        if (result.Status == GuestAdoptionStatus.Deferred)
        {
            var pending = workspaces.Instance.Transfer.GetPendingAdoptionTask(guestKey);
            Assert.NotNull(pending);
            clock.Advance(TimeSpan.FromSeconds(1));
            await pending;
        }
        else
        {
            Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
        }

        var userWs = workspaces.Instance.GetOrCreate(userKey);
        var adopted = Assert.Single(userWs.AudioService.GetTracks());
        Assert.True(File.Exists(adopted.FullPath));
        Assert.Equal("streaming-audio", File.ReadAllText(adopted.FullPath));
    }

    [Fact]
    public async Task Maintenance_DeletesOnlyValidWorkspaceDirectoriesAndPreservesOthers()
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

        var deleted = (await workspaces.Instance.RunMaintenanceAsync(TestContext.Current.CancellationToken)).OrphanedDirectories;

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(orphanWsDir));
        Assert.True(Directory.Exists(keysDir));
        Assert.True(File.Exists(keyFile));
    }

    [Fact]
    public async Task Cleanup_KeepsTransferFolderUntilReleased()
    {
        using var manager = new TestWorkspaceManager();
        var source = manager.Directory.SubDirectory(WorkspaceKey.CreateGuest());
        var folders = manager.Instance.Folders;
        var folder = folders.TryRenameForDeletion(source, forTransfer: true);
        Assert.NotNull(folder);

        var ct = TestContext.Current.CancellationToken;
        await manager.Instance.RunMaintenanceAsync(ct);
        Assert.True(Directory.Exists(folder));

        folders.EndTransfer(folder);
        await manager.Instance.RunMaintenanceAsync(ct);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task Maintenance_EvictsGuestExceedingMaxLifetimeEvenWithActiveTabs()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var limits = SoundChanger.Tests.Testing.Builders.TestOptions.AudioLimits(o => o.GuestMaxLifetimeMinutes = 360);
        using var workspaces = new TestWorkspaceManager(clock, limits: limits);

        var activeGuest = workspaces.CreateGuestWorkspace(out var guestKey);
        using var activeGuestTab = activeGuest.OpenTab();
        WorkspaceCloseReason? reason = null;
        activeGuest.Closed += r => reason = r;
        workspaces.AddTextFile(activeGuest, "held.wav", "data");

        var activeUser = workspaces.CreateUserWorkspace("google:stay", out var userKey);
        using var activeUserTab = activeUser.OpenTab();
        workspaces.AddTextFile(activeUser, "keep.wav", "data");

        clock.Advance(TimeSpan.FromHours(6));
        activeGuest.MarkActive();

        var removed = (await workspaces.Instance.RunMaintenanceAsync(TestContext.Current.CancellationToken)).InactiveWorkspaces;

        Assert.Equal(1, removed);
        Assert.False(workspaces.Instance.TryGet(guestKey, out _));
        Assert.Equal(WorkspaceCloseReason.Expired, reason);
        Assert.False(Directory.Exists(activeGuest.RootPath));
        Assert.True(workspaces.Instance.TryGet(userKey, out _));
    }

    [Fact]
    public void GetOrCreate_OnlyEvictsSilentGuestUnderPressureAndRaisesClosed()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxLiveGuestWorkspaces = 1 });
        var guest = manager.CreateGuestWorkspace(out var key);
        using var guestTab = guest.OpenTab();
        WorkspaceCloseReason? reason = null;
        guest.Closed += r => reason = r;
        manager.Clock.Advance(guest.Limits.GuestTabIdle);
        guest.MarkActive();
        Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() => manager.CreateGuestWorkspace(out _));
        Assert.Null(reason);
        manager.Clock.Advance(guest.Limits.GuestTabIdle);
        manager.CreateGuestWorkspace(out _);
        Assert.Equal(WorkspaceCloseReason.Evicted, reason);
        Assert.False(manager.Instance.TryGet(key, out _));
    }

    [Fact]
    public void GetOrCreate_EnforcesPerNetworkCapAcrossDistinct56Prefixes()
    {
        using var manager = new TestWorkspaceManager();
        using var tabs = new DisposableBag();
        for (var i = 1; i <= 20; i++)
        {
            tabs.Track(manager.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), $"2001:db8:1:{i:x}00::/56").OpenTab());
        }
        Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() =>
            manager.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "2001:db8:1:ff00::/56"));
        manager.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "2001:db8:2:ff00::/56");
    }

    [Theory]
    [InlineData("2001:db8:1:2300::/56", "2001:db8:1::/48")]
    [InlineData("192.0.2.1", null)]
    [InlineData("unknown", null)]
    [InlineData(null, null)]
    public void ClientNetwork_GroupsIpv6By48(string? ip, string? expected) =>
        Assert.Equal(expected, ClientNetwork.FromNormalizedIp(ip));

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
        using var ws1Tab = ws1.OpenTab();
        clock.Advance(TimeSpan.FromMinutes(1));
        var ws2 = workspaces.Instance.GetOrCreate(key2, "198.51.100.1");
        using var ws2Tab = ws2.OpenTab();

        // Both workspaces for this IP have active tabs -> third workspace is rejected.
        Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() =>
            workspaces.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "198.51.100.1"));

        // Closing one tab allows eviction of the idle guest so a new one from the same IP succeeds.
        ws1Tab.Dispose();
        var key3 = WorkspaceKey.CreateGuest();
        var ws3 = workspaces.Instance.GetOrCreate(key3, "198.51.100.1");
        using var ws3Tab = ws3.OpenTab();
        Assert.False(workspaces.Instance.TryGet(key1, out _));

        // A different IP can occupy the 3rd global slot, then a 4th active guest hits MaxLiveGuestWorkspaces.
        var wsOther = workspaces.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "198.51.100.2");
        using var wsOtherTab = wsOther.OpenTab();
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
        Assert.True(userWs.CommittedBytes <= userWs.QuotaBytes);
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
        using var ws1Tab = ws1.OpenTab();
        var ws2 = workspaces.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), clientIp: "  ");
        using var ws2Tab = ws2.OpenTab();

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
        using var activeGuestTab = activeGuest.OpenTab();
        WorkspaceCloseReason? reason = null;
        activeGuest.Closed += r => reason = r;
        workspaces.AddTextFile(activeGuest, "held.wav", "data");

        clock.Advance(TimeSpan.FromHours(2));
        var removed = (await workspaces.Instance.RunMaintenanceAsync(TestContext.Current.CancellationToken)).InactiveWorkspaces;

        Assert.Equal(1, removed);
        Assert.Equal(WorkspaceCloseReason.Expired, reason);
        Assert.False(Directory.Exists(activeGuest.RootPath));

        // Open circuit still holding the evicted IUserWorkspace reference must not write or run jobs.
        Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() => activeGuest.ReserveWrite(1024));
        await Assert.ThrowsAsync<SoundChanger.Core.Services.UserFacingException>(() =>
            activeGuest.RunJobAsync(
                SoundChanger.Core.Jobs.AudioJobKind.Processing,
                _ => Task.FromResult(true),
                TestContext.Current.CancellationToken));
        Assert.Equal(WorkspaceCloseReason.Expired, reason);
        Assert.False(Directory.Exists(activeGuest.RootPath));
    }

    [Fact]
    public async Task RunJobAsync_PeaksKind_ThrowsArgumentOutOfRange()
    {
        using var workspaces = new TestWorkspaceManager();
        var guest = workspaces.CreateGuestWorkspace(out _);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            guest.RunJobAsync(
                SoundChanger.Core.Jobs.AudioJobKind.Peaks,
                _ => Task.FromResult(true),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Maintenance_SkipsWorkspaceWithReservedPath()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var limits = SoundChanger.Tests.Testing.Builders.TestOptions.AudioLimits(o => o.GuestMaxLifetimeMinutes = 60);
        using var workspaces = new TestWorkspaceManager(clock, limits: limits);
        var ct = TestContext.Current.CancellationToken;

        var reservedGuest = workspaces.CreateGuestWorkspace(out var reservedKey);
        workspaces.AddTextFile(reservedGuest, "held.wav", "data");
        using var reservation = reservedGuest.ReserveWrite(0, Path.Combine(reservedGuest.RootPath, "inflight.wav"));

        clock.Advance(TimeSpan.FromHours(3));
        var removedWhileReserved = (await workspaces.Instance.RunMaintenanceAsync(ct)).InactiveWorkspaces;

        Assert.Equal(0, removedWhileReserved);
        Assert.True(workspaces.Instance.TryGet(reservedKey, out _));

        reservation.Dispose();
        var removedAfterRelease = (await workspaces.Instance.RunMaintenanceAsync(ct)).InactiveWorkspaces;

        Assert.Equal(1, removedAfterRelease);
        Assert.False(workspaces.Instance.TryGet(reservedKey, out _));
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_PurgesTempAndConverted_AndDefersMovedNotification()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager();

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

        Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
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
    public async Task MoveGuestWorkspaceToUserAsync_BusyGuest_ReturnsDeferred_SealsGuest_AndAdoptsAfterReservationReleased()
    {
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager(clock);

        var busyGuest = workspaces.CreateGuestWorkspace(out var busyKey);
        var movedRaised = 0;
        busyGuest.Moved += () => Interlocked.Increment(ref movedRaised);
        workspaces.AddWaveTrack(busyGuest, "busy.wav", seconds: 1.0);
        var userKey = WorkspaceKey.ForUser("google:busy-user");

        var reservation = busyGuest.ReserveWrite(0, Path.Combine(busyGuest.RootPath, "writing.wav"));
        try
        {
            var deferred = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(busyKey, userKey, ct);
            Assert.Equal(GuestAdoptionStatus.Deferred, deferred.Status);
            Assert.Equal(0, deferred.FilesMoved);

            var sealEx = Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() => busyGuest.EnsureAcceptingNewWork());
            Assert.Equal(SoundChanger.Core.Services.UserFacingException.WorkspaceMoving().Message, sealEx.Message);
            Assert.True(workspaces.Instance.TryGet(busyKey, out _));
            Assert.False(workspaces.Instance.IsGuestKeyRevoked(busyKey));

            var userWsBefore = workspaces.Instance.GetOrCreate(userKey);
            Assert.Equal(GuestAdoptionStatus.Deferred, userWsBefore.AdoptionNotice?.Status);
        }
        finally
        {
            reservation.Dispose();
        }

        var pending = workspaces.Instance.Transfer.GetPendingAdoptionTask(busyKey);
        Assert.NotNull(pending);
        clock.Advance(TimeSpan.FromSeconds(1));
        await pending;

        var userWs = workspaces.Instance.GetOrCreate(userKey);
        var adopted = Assert.Single(userWs.AudioService.GetTracks());
        Assert.Equal("busy", adopted.FileNameWithoutExtension);
        Assert.False(workspaces.Instance.TryGet(busyKey, out _));
        Assert.True(workspaces.Instance.IsGuestKeyRevoked(busyKey));
        Assert.Equal(1, movedRaised);
        Assert.Equal(GuestAdoptionStatus.Completed, userWs.AdoptionNotice?.Status);
        Assert.Null(userWs.AdoptionNotice?.NotifyMovedCallback);
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_BusyBeyondMaxWait_ForcesAdoptionOfRegisteredTracks()
    {
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager(clock);

        var busyGuest = workspaces.CreateGuestWorkspace(out var busyKey);
        workspaces.AddWaveTrack(busyGuest, "stuck.wav", seconds: 1.0);
        var userKey = WorkspaceKey.ForUser("google:forced-user");

        using var neverReleased = busyGuest.ReserveWrite(0, Path.Combine(busyGuest.RootPath, "stuck-job.wav"));

        var deferred = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(busyKey, userKey, ct);
        Assert.Equal(GuestAdoptionStatus.Deferred, deferred.Status);

        var pending = workspaces.Instance.Transfer.GetPendingAdoptionTask(busyKey);
        Assert.NotNull(pending);
        clock.Advance(workspaces.Instance.Transfer.AdoptionMaxWait + TimeSpan.FromSeconds(1));
        await pending;

        var userWs = workspaces.Instance.GetOrCreate(userKey);
        var migrated = Assert.Single(userWs.AudioService.GetTracks());
        Assert.Equal("stuck", migrated.FileNameWithoutExtension);
        Assert.False(workspaces.Instance.TryGet(busyKey, out _));
        Assert.True(workspaces.Instance.IsGuestKeyRevoked(busyKey));

        var closedEx = Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() => busyGuest.ReserveWrite(1024));
        Assert.Equal(SoundChanger.Core.Services.UserFacingException.WorkspaceExpired().Message, closedEx.Message);
    }

    [Fact]
    public async Task Maintenance_SkipsGuestSealedForAdoption()
    {
        var clock = TestClock.Create();
        var limits = SoundChanger.Tests.Testing.Builders.TestOptions.AudioLimits(o => o.GuestMaxLifetimeMinutes = 60);
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager(clock, limits: limits);

        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        workspaces.AddTextFile(guest, "sealed.wav", "data");
        ((UserWorkspace)guest).SealForAdoption();

        clock.Advance(TimeSpan.FromHours(3));
        var removed = (await workspaces.Instance.RunMaintenanceAsync(ct)).InactiveWorkspaces;

        Assert.Equal(0, removed);
        Assert.True(workspaces.Instance.TryGet(guestKey, out _));
        Assert.True(Directory.Exists(guest.RootPath));
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_DestinationFailure_KeepsGuestFilesAndRetries()
    {
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager(clock);

        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        var guestTrack = workspaces.AddWaveTrack(guest, "retry.wav", seconds: 0.5);
        var userKey = WorkspaceKey.ForUser("google:retry-user");

        // Obstruct the destination workspace directory path with a regular file so Directory.CreateDirectory throws IOException.
        var obstructingPath = Path.Combine(workspaces.Directory.RootPath, userKey);
        File.WriteAllText(obstructingPath, "blocker");

        var firstAttempt = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);
        Assert.Equal(GuestAdoptionStatus.Deferred, firstAttempt.Status);
        Assert.True(Directory.Exists(guest.RootPath));
        Assert.True(File.Exists(guestTrack.FullPath));
        Assert.True(workspaces.Instance.TryGet(guestKey, out _));
        Assert.False(workspaces.Instance.IsGuestKeyRevoked(guestKey));

        File.Delete(obstructingPath);
        var pending = workspaces.Instance.Transfer.GetPendingAdoptionTask(guestKey);
        Assert.NotNull(pending);
        clock.Advance(TimeSpan.FromSeconds(1));
        await pending;

        var userWs = workspaces.Instance.GetOrCreate(userKey);
        var migrated = Assert.Single(userWs.AudioService.GetTracks());
        Assert.Equal("retry", migrated.FileNameWithoutExtension);
        Assert.False(Directory.Exists(guest.RootPath));
        Assert.True(workspaces.Instance.IsGuestKeyRevoked(guestKey));
        Assert.Equal(GuestAdoptionStatus.Completed, userWs.AdoptionNotice?.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoveGuestWorkspaceToUserAsync_PerFileFailure_RetriesBeforeReportingLoss(bool recover)
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager();
        var user = workspaces.CreateUserWorkspace("google:perfile", out var userKey);
        var blocker = Path.Combine(user.RootPath, "blocked.wav");
        Directory.CreateDirectory(blocker);

        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        var blocked = workspaces.AddTextFile(guest, "blocked.wav", "retry");
        var childPath = Path.Combine(guest.RootPath, "good.wav");
        await File.WriteAllTextAsync(childPath, "will-succeed", ct);
        guest.AudioService.AddTrack(AudioFile.FromFilePath(childPath) with { ParentId = blocked.Id, Kind = AudioFileKind.Effect });

        var result = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);
        Assert.Equal(GuestAdoptionStatus.Deferred, result.Status);
        Assert.True(File.Exists(blocked.FullPath));
        Assert.False(user.HasReservedPaths);
        Assert.Equal("good.wav", Assert.Single(user.AudioService.GetTracks()).FileName);

        var pending = workspaces.Instance.Transfer.GetPendingAdoptionTask(guestKey);
        Assert.NotNull(pending);
        if (recover)
        {
            Directory.Delete(blocker);
            workspaces.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        else
        {
            for (int i = 0; i < 100 && !pending.IsCompleted; i++)
            {
                workspaces.Clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(10, ct);
            }
        }

        await pending.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal(GuestAdoptionStatus.Completed, user.AdoptionNotice?.Status);
        Assert.Equal(recover ? 0 : 1, user.AdoptionNotice?.FilesFailed);
        if (recover)
        {
            var tracks = user.AudioService.GetTracks();
            Assert.Equal(2, user.AdoptionNotice?.FilesMoved);
            Assert.Equal(tracks.Single(t => t.FileName == "blocked.wav").Id, tracks.Single(t => t.FileName == "good.wav").ParentId);
        }
        Assert.False(user.HasReservedPaths);
        Assert.False(Directory.Exists(guest.RootPath));
        Assert.Equal(recover ? ["blocked.wav", "good.wav"] : new[] { "good.wav" },
            user.AudioService.GetTracks().Select(t => t.FileName).Order());
    }

    [Fact]
    public void EvictedWorkspace_CannotDeleteFilesInReplacementSession()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxLiveGuestWorkspaces = 1 });
        var old = manager.CreateGuestWorkspace(out var key);
        var original = manager.AddTextFile(old, "same.mp3", "old");
        manager.CreateGuestWorkspace(out _);
        var replacement = manager.Instance.GetOrCreate(key);
        var current = manager.AddTextFile(replacement, "same.mp3", "new");
        Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() => old.AudioService.DeleteTrack(original.Id));
        Assert.Equal("new", File.ReadAllText(current.FullPath));
    }

    [Theory]
    [InlineData(750, 0)]
    [InlineData(650, 1)]
    public async Task Adoption_ChargesOnlyUserBudget(int occupiedKiB, int expectedMoved)
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var active = manager.CreateUserWorkspace("google:active", out _);
        using var activeTab = active.OpenTab();
        manager.AddTextFile(active, "existing.mp3", new string('a', occupiedKiB * 1024));
        var user = manager.CreateUserWorkspace("google:incoming", out var userKey);
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        manager.AddTextFile(guest, "incoming.mp3", new string('b', 150 * 1024));
        var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, TestContext.Current.CancellationToken);
        Assert.Equal(expectedMoved, result.FilesMoved);
        Assert.Equal(1 - expectedMoved, result.FilesDroppedForQuota);
        Assert.False(user.HasReservedPaths);
        Assert.Equal(0, user.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Adoption_NewestEditRequiresItsOriginalWithinQuota(bool pairFits)
    {
        var ct = TestContext.Current.CancellationToken;
        var sourceBytes = AudioTestFiles.GetWaveBytes(2).Length;
        var quota = pairFits ? sourceBytes + 32 * 1024 : 32 * 1024;
        using var manager = new TestWorkspaceManager(limits: new() { UserQuotaMegabytes = quota / 1048576d });
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var user = manager.CreateUserWorkspace("google:limited", out var userKey);
        var original = manager.AddWaveTrack(guest, "original.wav", seconds: 2);
        var other = manager.AddTextFile(guest, "other.wav", new string('x', 64 * 1024));
        var edit = await guest.AudioService.CutAsync(original.Id,
            new AudioCutSettings { StartSeconds = 0, EndSeconds = 0.1, OutputFormat = AudioOutputFormat.Wav }, ct);
        File.SetLastWriteTimeUtc(original.FullPath, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(other.FullPath, DateTime.UtcNow.AddMinutes(-1));

        var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);

        Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
        Assert.Equal(pairFits ? 2 : 0, result.FilesMoved);
        Assert.Equal(pairFits ? 1 : 3, result.FilesDroppedForQuota);
        Assert.Equal(0, result.FilesFailed);
        if (pairFits)
        {
            var migrated = Assert.Single(user.AudioService.GetTracks(AudioFileKind.Cut));
            Assert.Equal(edit.SourceId, migrated.SourceId);
            var next = await user.AudioService.CutAsync(migrated.Id,
                new AudioCutSettings { StartSeconds = 0, EndSeconds = 0.05, OutputFormat = AudioOutputFormat.Wav }, ct);
            Assert.Equal(TimeSpan.FromSeconds(0.05), next.Duration);
        }
        else
        {
            Assert.Empty(user.AudioService.GetTracks());
        }
    }

    [Fact]
    public void MovePlaybackPair_KeepsTheSameNativeFile()
    {
        using var dir = new TestDirectory();
        var playback = dir.WriteText("guest/track.mp3", "preview");
        var retained = dir.WriteText("guest/track.source", "native");
        var destination = Path.Combine(dir.SubDirectory("user"), "new.mp3");
        using (var handle = File.OpenHandle(retained, FileMode.Open, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete))
        {
            SoundChanger.Core.Utils.StorageFileHelper.MovePlaybackPair(playback, destination, retained);

            // Writes through a handle opened before the move must reach the destination.
            RandomAccess.Write(handle, "N"u8, 0);
        }

        Assert.Equal("Native", File.ReadAllText(Path.ChangeExtension(destination, ".source")));
        Assert.Equal("preview", File.ReadAllText(destination));
        Assert.False(File.Exists(retained));
        Assert.False(File.Exists(playback));
    }

    [Fact]
    public async Task Adoption_FailedPlaybackMoveRestoresPrivateSourceAndDefersDependentEdits()
    {
        var ct = TestContext.Current.CancellationToken;
        // The source fits the user pool. Charging its edit before the source can move would evict this user.
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var idle = manager.CreateUserWorkspace("google:idle", out var idleKey);
        var user = manager.CreateUserWorkspace("google:retry-pair", out var userKey);
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var idleTrack = manager.AddTextFile(idle, "old.wav", new string('a', (int)idle.Limits.MaxUserStorageBytes - 13));
        var blocker = Directory.CreateDirectory(Path.Combine(user.RootPath, "track.mp3"));
        Directory.CreateDirectory(guest.RootPath);
        var path = Path.Combine(guest.RootPath, "track.mp3");
        await File.WriteAllTextAsync(path, "preview", ct);
        var source = guest.AudioService.AddTrack(AudioFile.FromFilePath(path) with
        {
            RetainedSourceInfo = new AudioMediaInfo(TimeSpan.FromSeconds(1), 44100, 1)
        });
        await File.WriteAllTextAsync(source.RetainedSourcePath!, "native", ct);
        var childPath = Path.Combine(guest.RootPath, "edited.wav");
        await File.WriteAllTextAsync(childPath, "edit", ct);
        guest.AudioService.AddTrack(AudioFile.FromFilePath(childPath) with
        {
            Kind = AudioFileKind.Effect, ParentId = source.Id, SourceId = source.SourceId,
            Edits = [new AudioEdit.Effects(AudioEffectsSettings.Default)]
        });

        var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);
        Assert.Equal(GuestAdoptionStatus.Deferred, result.Status);
        Assert.Empty(user.AudioService.GetTracks());
        Assert.False(File.Exists(Path.Combine(user.RootPath, "track.source")));
        Assert.Equal("native", await File.ReadAllTextAsync(source.RetainedSourcePath!, ct));
        Assert.True(manager.Instance.TryGet(idleKey, out _));
        idle.AudioService.DeleteTrack(idleTrack.Id);
        Assert.False(user.HasReservedPaths);

        var pending = manager.Instance.Transfer.GetPendingAdoptionTask(guestKey);
        Assert.NotNull(pending);
        blocker.Delete();
        manager.Clock.Advance(TimeSpan.FromSeconds(1));
        await pending.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal(2, user.AdoptionNotice?.FilesMoved);
        Assert.Equal("native", await File.ReadAllTextAsync(Path.Combine(user.RootPath, "track.source"), ct));
        Assert.False(user.HasReservedPaths);
    }

    [Fact]
    public async Task Adoption_BlockedOriginalPreservesNewestEditBeforeOlderTrack()
    {
        var ct = TestContext.Current.CancellationToken;
        using var manager = new TestWorkspaceManager(limits: new() { UserQuotaMegabytes = 100d / 1024 });
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var user = manager.CreateUserWorkspace("google:limited", out var userKey);
        var original = manager.AddTextFile(guest, "original.wav", new string('o', 40 * 1024));
        var older = manager.AddTextFile(guest, "older.wav", new string('a', 30 * 1024));
        var edit = Path.Combine(guest.RootPath, "edit.wav");
        File.WriteAllBytes(edit, new byte[40 * 1024]);
        guest.AudioService.AddTrack(AudioFile.FromFilePath(edit) with
        {
            Kind = AudioFileKind.Effect, ParentId = original.Id, SourceId = original.SourceId,
            Edits = [new AudioEdit.Effects(AudioEffectsSettings.Default)]
        });
        File.SetLastWriteTimeUtc(original.FullPath, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(older.FullPath, DateTime.UtcNow.AddMinutes(-1));
        var blocker = Directory.CreateDirectory(Path.Combine(user.RootPath, "original.wav"));

        var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);
        Assert.Equal(GuestAdoptionStatus.Deferred, result.Status);
        var pending = manager.Instance.Transfer.GetPendingAdoptionTask(guestKey);
        Assert.NotNull(pending);
        blocker.Delete();
        manager.Clock.Advance(TimeSpan.FromSeconds(1));
        await pending.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var tracks = user.AudioService.GetTracks();
        Assert.Equal(["edit.wav", "original.wav"], tracks.Select(t => t.FileName).Order());
        Assert.Equal(tracks.Single(t => t.FileName == "original.wav").Id, tracks.Single(t => t.FileName == "edit.wav").ParentId);
        Assert.Equal(1, user.AdoptionNotice?.FilesDroppedForQuota);
        Assert.Equal(0, user.ReservedBytes);
    }

    [Fact]
    public async Task Adoption_BlockedNewerFileKeepsItsPlaceInQuotaOnRetry()
    {
        using var manager = new TestWorkspaceManager(limits: new() { UserQuotaMegabytes = 1 });
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var user = manager.CreateUserWorkspace("google:limited", out var userKey);
        var old = manager.AddTextFile(guest, "old.mp3", new string('o', 200 * 1024));
        File.SetLastWriteTimeUtc(old.FullPath, DateTime.UtcNow.AddMinutes(-1));
        manager.AddTextFile(guest, "new.mp3", new string('n', 900 * 1024));
        var blocker = Directory.CreateDirectory(Path.Combine(user.RootPath, "new.mp3"));

        var ct = TestContext.Current.CancellationToken;
        var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);
        Assert.Equal(GuestAdoptionStatus.Deferred, result.Status);
        Assert.Empty(user.AudioService.GetTracks());
        var pending = manager.Instance.Transfer.GetPendingAdoptionTask(guestKey);
        Assert.NotNull(pending);
        blocker.Delete();
        manager.Clock.Advance(TimeSpan.FromSeconds(1));
        await pending.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal("new.mp3", Assert.Single(user.AudioService.GetTracks()).FileName);
        Assert.Equal(1, user.AdoptionNotice?.FilesDroppedForQuota);
        Assert.Equal(0, user.AdoptionNotice?.FilesFailed);
    }

    [Fact]
    public async Task MoveGuestWorkspace_KeepsCover()
    {
        using var workspaces = new TestWorkspaceManager();
        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        var user = workspaces.CreateUserWorkspace("google:cover", out var userKey);
        var closed = false;
        guest.Closed += _ => closed = true;
        var path = AudioTestFiles.WriteWave(guest.RootPath, "cover.wav", 1);
        var track = guest.AudioService.AddTrack(AudioFile.FromFilePath(path) with { Cover = new CoverArt([1, 2]) });

        await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, TestContext.Current.CancellationToken);
        var moved = Assert.Single(user.AudioService.GetTracks());
        Assert.False(closed);
        Assert.Same(track.Cover, moved.Cover);
        Assert.Equal(track.ArtworkUrl, moved.ArtworkUrl);
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_RespectsUserInFlightReservations()
    {
        var limits = SoundChanger.Tests.Testing.Builders.TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 5;
            o.UserQuotaMegabytes = 2;
        });
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager(limits: limits);

        var userWs = workspaces.CreateUserWorkspace("google:reserved-quota", out var userKey);
        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        Directory.CreateDirectory(guest.RootPath);
        var guestFile = Path.Combine(guest.RootPath, "one-meg.mp3");
        File.WriteAllBytes(guestFile, new byte[1024 * 1024]);
        guest.AudioService.AddTrack(SoundChanger.Core.Models.AudioFile.FromFilePath(guestFile, guest.RootPath));

        using var inFlight = userWs.ReserveWrite((long)(1.5 * 1024 * 1024));

        var result = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);

        Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
        Assert.Equal(0, result.FilesMoved);
        Assert.Equal(1, result.FilesDroppedForQuota);
        Assert.Equal(1024 * 1024, result.BytesDroppedForQuota);
        Assert.Equal(1, userWs.AdoptionNotice?.FilesDroppedForQuota);
        Assert.Empty(userWs.AudioService.GetTracks());
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_PersistentFailureAfterForcedAttempts_UnsealsGuestAndSetsFailedNotice()
    {
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager(clock);

        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        var guestTrack = workspaces.AddWaveTrack(guest, "keep.wav", seconds: 0.5);
        var userKey = WorkspaceKey.ForUser("google:giveup-user");

        // Permanently obstruct the destination workspace path so every adoption attempt fails.
        var obstructingPath = Path.Combine(workspaces.Directory.RootPath, userKey);
        File.WriteAllText(obstructingPath, "permanent-blocker");

        var deferred = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);
        Assert.Equal(GuestAdoptionStatus.Deferred, deferred.Status);

        var pending = workspaces.Instance.Transfer.GetPendingAdoptionTask(guestKey);
        Assert.NotNull(pending);

        // Jump past AdoptionMaxWait and drive the 30 bounded forced attempts until completion.
        clock.Advance(workspaces.Instance.Transfer.AdoptionMaxWait + TimeSpan.FromSeconds(1));
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!pending.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(10, ct);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        await pending.WaitAsync(TimeSpan.FromSeconds(2), ct);

        Assert.True(Directory.Exists(guest.RootPath));
        Assert.True(File.Exists(guestTrack.FullPath));
        Assert.True(workspaces.Instance.TryGet(guestKey, out _));
        Assert.False(workspaces.Instance.IsGuestKeyRevoked(guestKey));

        // Guest was unsealed so it is no longer stuck and normal eviction can reclaim it later.
        guest.EnsureAcceptingNewWork();

        var userWs = workspaces.Instance.GetOrCreate(userKey);
        Assert.Equal(GuestAdoptionStatus.Failed, userWs.AdoptionNotice?.Status);
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_SecondAccountOnBusyGuest_DoesNotGetStuckDeferredNotice()
    {
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager(clock);

        var busyGuest = workspaces.CreateGuestWorkspace(out var busyKey);
        workspaces.AddWaveTrack(busyGuest, "race.wav", seconds: 0.5);
        var userAKey = WorkspaceKey.ForUser("google:user-a");
        var userBKey = WorkspaceKey.ForUser("google:user-b");

        var reservation = busyGuest.ReserveWrite(0, Path.Combine(busyGuest.RootPath, "active.wav"));
        Task? pending;
        try
        {
            var first = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(busyKey, userAKey, ct);
            var second = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(busyKey, userBKey, ct);

            Assert.Equal(GuestAdoptionStatus.Deferred, first.Status);
            Assert.Equal(GuestAdoptionStatus.Deferred, second.Status);
            Assert.Equal(GuestAdoptionStatus.Deferred, workspaces.Instance.GetOrCreate(userAKey).AdoptionNotice?.Status);
            Assert.Null(workspaces.Instance.GetOrCreate(userBKey).AdoptionNotice);

            pending = workspaces.Instance.Transfer.GetPendingAdoptionTask(busyKey);
            Assert.NotNull(pending);
        }
        finally
        {
            reservation.Dispose();
        }

        // Even after the guest goes idle during the 1s poll window, a racing second account must not steal it.
        var lateRace = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(busyKey, userBKey, ct);
        Assert.Equal(GuestAdoptionStatus.Deferred, lateRace.Status);
        Assert.Empty(workspaces.Instance.GetOrCreate(userBKey).AudioService.GetTracks());
        Assert.Null(workspaces.Instance.GetOrCreate(userBKey).AdoptionNotice);

        clock.Advance(TimeSpan.FromSeconds(1));
        await pending;

        Assert.Single(workspaces.Instance.GetOrCreate(userAKey).AudioService.GetTracks());
        Assert.Equal(GuestAdoptionStatus.Completed, workspaces.Instance.GetOrCreate(userAKey).AdoptionNotice?.Status);
        Assert.Empty(workspaces.Instance.GetOrCreate(userBKey).AudioService.GetTracks());
        Assert.Null(workspaces.Instance.GetOrCreate(userBKey).AdoptionNotice);
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_BusyGuestWithZeroTracks_ClearsDeferredNoticeInsteadOfFalseMoved()
    {
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager(clock);

        var busyGuest = workspaces.CreateGuestWorkspace(out var busyKey);
        var userKey = WorkspaceKey.ForUser("google:empty-deferred");

        // Simulate an in-flight download that fails before registering any track.
        var reservation = busyGuest.ReserveWrite(0, Path.Combine(busyGuest.RootPath, "failed-download.part"));
        Task? pending;
        try
        {
            var deferred = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(busyKey, userKey, ct);
            Assert.Equal(GuestAdoptionStatus.Deferred, deferred.Status);
            Assert.Equal(GuestAdoptionStatus.Deferred, workspaces.Instance.GetOrCreate(userKey).AdoptionNotice?.Status);

            pending = workspaces.Instance.Transfer.GetPendingAdoptionTask(busyKey);
            Assert.NotNull(pending);
        }
        finally
        {
            reservation.Dispose();
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        await pending;

        var userWs = workspaces.Instance.GetOrCreate(userKey);
        Assert.Empty(userWs.AudioService.GetTracks());
        Assert.Null(userWs.AdoptionNotice);
        Assert.True(workspaces.Instance.IsGuestKeyRevoked(busyKey));
    }

    [Fact]
    public void ResolveFilePath_ValidatesContainment()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 10, 0, 0, TimeSpan.Zero));
        using var workspaces = new TestWorkspaceManager(clock);
        var ws = workspaces.CreateGuestWorkspace(out var key);
        var track = workspaces.AddTextFile(ws, "song.mp3", "audio");

        clock.Advance(TimeSpan.FromMinutes(10));

        var resolved = workspaces.Instance.ResolveFilePath(key, "song.mp3");
        Assert.Equal(Path.GetFullPath(track.FullPath), resolved);

        Assert.Null(workspaces.Instance.ResolveFilePath(key, "../song.mp3"));
        Assert.Null(workspaces.Instance.ResolveFilePath("invalid-key", "song.mp3"));
        Assert.Null(workspaces.Instance.ResolveFilePath(key, "missing.mp3"));
    }

    [Fact]
    public async Task GetOrCreate_RevokedGuestKey_ThrowsWorkspaceExpired()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager();
        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        workspaces.AddTextFile(guest, "track.mp3", "audio");

        var result = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(
            guestKey,
            WorkspaceKey.ForUser("google:owner"),
            ct);

        Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
        Assert.True(workspaces.Instance.IsGuestKeyRevoked(guestKey));

        var ex = Assert.Throws<SoundChanger.Core.Services.UserFacingException>(() =>
            workspaces.Instance.GetOrCreate(guestKey));
        Assert.Contains("expired", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IsGuestKeyRevoked_ExpiresAfterCookieLifetime()
    {
        var clock = TestClock.Create(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var ct = TestContext.Current.CancellationToken;
        var workspaceOptions = SoundChanger.Tests.Testing.Builders.TestOptions.Workspace(o =>
            o.CookieLifetimeDays = 30);
        using var workspaces = new TestWorkspaceManager(clock: clock, workspaceOptions: workspaceOptions);
        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        workspaces.AddTextFile(guest, "track.mp3", "audio");

        var result = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(
            guestKey,
            WorkspaceKey.ForUser("google:owner-ttl"),
            ct);

        Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
        Assert.True(workspaces.Instance.IsGuestKeyRevoked(guestKey));

        clock.Advance(TimeSpan.FromDays(8));
        Assert.True(workspaces.Instance.IsGuestKeyRevoked(guestKey));

        clock.Advance(TimeSpan.FromDays(23));
        Assert.False(workspaces.Instance.IsGuestKeyRevoked(guestKey));
    }

    [Fact]
    public async Task MoveGuestWorkspace_FileMoveFails_LogsWarningToInjectedLogger()
    {
        var ct = TestContext.Current.CancellationToken;
        var loggerFactory = new CapturingLoggerFactory();
        using var workspaces = new TestWorkspaceManager(loggerFactory: loggerFactory);
        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        var user = workspaces.CreateUserWorkspace("google:logger-check", out var userKey);
        workspaces.AddTextFile(guest, "locked.mp3", "audio");

        // Block the target path with a non-empty directory so File.Move/File.Copy fail
        // deterministically on both Windows and Linux (POSIX rename/open fails with EISDIR even as root).
        var blockerDir = Path.Combine(user.RootPath, "locked.mp3");
        Directory.CreateDirectory(blockerDir);
        File.WriteAllText(Path.Combine(blockerDir, "keep"), "x");

        try
        {
            var result = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);
            Assert.Equal(GuestAdoptionStatus.Deferred, result.Status);
        }
        finally
        {
            if (Directory.Exists(blockerDir))
            {
                Directory.Delete(blockerDir, recursive: true);
            }
        }

        Assert.Contains(
            loggerFactory.Entries,
            e => e.Level == LogLevel.Warning
                 && e.Category.Contains(nameof(GuestTransfer), StringComparison.Ordinal)
                 && !e.Message.Contains(guestKey, StringComparison.Ordinal)
                 && !e.Message.Contains("locked.mp3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_CaseVariantNames_MovesBoth()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Case-sensitive filename test requires Linux.");

        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager();
        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        var user = workspaces.CreateUserWorkspace("google:case-variant", out var userKey);

        workspaces.AddWaveTrack(guest, "Song.wav", seconds: 0.5);
        workspaces.AddWaveTrack(guest, "song.wav", seconds: 0.5);

        var result = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);

        Assert.Equal(GuestAdoptionStatus.Completed, result.Status);
        Assert.Equal(2, result.FilesMoved);
        Assert.Equal(0, result.FilesFailed);
        var names = user.AudioService.GetTracks()
            .Select(static t => t.FileName)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["Song.wav", "song.wav"], names);
        Assert.All(user.AudioService.GetTracks(), t => Assert.True(File.Exists(t.FullPath)));
    }

    [Fact]
    public void OrderForAdoption_DuplicateOriginalSourceId_DoesNotThrowAndReturnsBoth()
    {
        using var dir = new TestDirectory();
        var sharedSourceId = Guid.NewGuid();
        var firstPath = AudioTestFiles.WriteWave(dir.RootPath, "first.wav", seconds: 0.5);
        var secondPath = AudioTestFiles.WriteWave(dir.RootPath, "second.wav", seconds: 0.5);
        var editPath = AudioTestFiles.WriteWave(dir.RootPath, "edit.wav", seconds: 0.5);

        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(firstPath, now.AddSeconds(-3));
        File.SetLastWriteTimeUtc(secondPath, now.AddSeconds(-2));
        File.SetLastWriteTimeUtc(editPath, now.AddSeconds(-1));

        var firstTrack = AudioFile.FromFilePath(firstPath, dir.RootPath) with { Id = 1, SourceId = sharedSourceId };
        var secondTrack = AudioFile.FromFilePath(secondPath, dir.RootPath) with { Id = 2, SourceId = sharedSourceId };
        var editTrack = AudioFile.FromFilePath(editPath, dir.RootPath) with
        {
            Id = 3,
            SourceId = sharedSourceId,
            ParentId = 2,
            Kind = AudioFileKind.Effect,
            Edits = [new AudioEdit.Effects(new AudioEffectsSettings { Tempo = 1.1 })]
        };

        var tracks = new Dictionary<string, AudioFile>(WorkspacePathGuard.PathComparer)
        {
            [firstTrack.FileName] = firstTrack,
            [secondTrack.FileName] = secondTrack,
            [editTrack.FileName] = editTrack
        };

        var ordered = GuestTransfer.OrderForAdoption(dir.RootPath, tracks)
            .Select(static f => f.Name)
            .ToArray();

        Assert.Equal(["second.wav", "edit.wav", "first.wav"], ordered);
    }

    [FfmpegFact]
    public async Task MoveGuestWorkspaceToUserAsync_InFlightUploadFinishesAfterSignIn_MovesTrackToUser()
    {
        var clock = TestClock.Create();
        var ct = TestContext.Current.CancellationToken;
        using var workspaces = new TestWorkspaceManager(clock);

        var guest = workspaces.CreateGuestWorkspace(out var guestKey);
        var userKey = WorkspaceKey.ForUser("google:mid-upload");
        var wavBytes = AudioTestFiles.GetWaveBytes(seconds: 0.5);

        var uploadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var stream = new FirstReadHookStream(wavBytes, async token =>
        {
            uploadStarted.TrySetResult();
            await releaseUpload.Task.WaitAsync(token).ConfigureAwait(false);
        });
        var uploadTask = guest.AudioService.ImportUploadAsync("upload.wav", wavBytes.Length, stream, ct);
        Task? pending = null;
        try
        {
            await uploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            var deferred = await workspaces.Instance.MoveGuestWorkspaceToUserAsync(guestKey, userKey, ct);
            Assert.Equal(GuestAdoptionStatus.Deferred, deferred.Status);
            pending = workspaces.Instance.Transfer.GetPendingAdoptionTask(guestKey);
            Assert.NotNull(pending);
        }
        finally
        {
            releaseUpload.TrySetResult();
        }

        var uploaded = await uploadTask.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(".wav", uploaded.Extension);

        clock.Advance(TimeSpan.FromSeconds(1));
        await pending!.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var userWs = workspaces.Instance.GetOrCreate(userKey);
        var adopted = Assert.Single(userWs.AudioService.GetTracks());
        Assert.Equal(".wav", adopted.Extension);
        Assert.True(File.Exists(adopted.FullPath));
        Assert.Equal(GuestAdoptionStatus.Completed, userWs.AdoptionNotice?.Status);
        Assert.Equal(1, userWs.AdoptionNotice?.FilesMoved);
        Assert.Equal(0, userWs.AdoptionNotice?.FilesFailed);
    }
}

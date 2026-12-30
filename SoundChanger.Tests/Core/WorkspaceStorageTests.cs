using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

public class WorkspaceStorageTests
{
    [Fact]
    public void UsedBytes_EqualsRegisteredTrackSizes_CommittedAddsReservations()
    {
        using var ws = new TestWorkspace();
        var workspace = ws.UserWorkspace;
        var track = ws.AddMp3StubTrack("original.mp3", sizeBytes: 120);
        workspace.Library.Add(track);
        var conversion = track with
        {
            Id = 42, ParentId = track.Id, Kind = AudioFileKind.Converted,
            FileNameWithoutExtension = "converted", SizeBytes = 70
        };
        workspace.Library.ImportRange([track, conversion, conversion]);
        using var pending = workspace.ReserveWrite(10);
        Assert.Equal(190, workspace.UsedBytes);
        Assert.Equal(200, workspace.CommittedBytes);
        workspace.Library.RemoveStale(track.Id);
        Assert.Equal(0, workspace.UsedBytes);
        Assert.Equal(10, workspace.CommittedBytes);
    }

    [Fact]
    public void UsedBytes_IgnoresUnregisteredFiles()
    {
        using var ws = new TestWorkspace();
        ws.Directory.WriteBytes("orphan.wav", new byte[4096]);
        Assert.Equal(4096, ws.UserWorkspace.MeasureDiskBytes());
        Assert.Equal(0, ws.UserWorkspace.UsedBytes);
        using var full = ws.UserWorkspace.ReserveWrite(ws.UserWorkspace.QuotaBytes);
    }

    [Fact]
    public void ReserveWrite_InFlightPartialFileIsNotDoubleCounted()
    {
        using var ws = new TestWorkspace(limits: new() { GuestQuotaMegabytes = 1 });
        using var staging = ws.UserWorkspace.OpenStaging(600 * 1024);
        File.WriteAllBytes(staging.GetPath("audio.part"), new byte[500 * 1024]);
        using var second = ws.UserWorkspace.ReserveWrite(400 * 1024);
        Assert.Equal(1000 * 1024, ws.UserWorkspace.CommittedBytes);
        Assert.Equal(0, ws.UserWorkspace.UsedBytes);
    }

    [Fact]
    public void Adjust_GrowBeyondQuota_ThrowsAndKeepsPreviousReservation()
    {
        using var ws = new TestWorkspace();
        using var staging = ws.UserWorkspace.OpenStaging(1024);
        Assert.Throws<UserFacingException>(() => staging.Reservation.Adjust(long.MaxValue));
        Assert.Equal(1024, staging.Reservation.Bytes);
        Assert.Equal(1024, ws.UserWorkspace.ReservedBytes);
        Assert.True(ws.UserWorkspace.IsPathReserved(staging.DirectoryPath));
    }

    [Fact]
    public void Adjust_Shrink_FreesBytesWithoutChecks()
    {
        var probes = 0;
        using var manager = new TestWorkspaceManager(availableFreeSpace: _ => ++probes == 1 ? long.MaxValue : 0);
        var ws = manager.CreateGuestWorkspace(out _);
        using var reservation = ws.ReserveWrite(100);
        reservation.Adjust(50);
        Assert.Equal(1, probes);
        Assert.Throws<UserFacingException>(() => reservation.Adjust(60));
        Assert.Equal(50, ws.ReservedBytes);
        Assert.Equal(50, reservation.Bytes);
    }

    [Fact]
    public void Dispose_ReleasesBytesAndPathsExactlyOnce()
    {
        using var ws = new TestWorkspace();
        var path = Path.Combine(ws.RootPath, "shared.mp3");
        using var first = ws.UserWorkspace.ReserveWrite(100, path);
        using var second = ws.UserWorkspace.ReserveWrite(200, path);
        first.Dispose();
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.Adjust(1));
        Assert.Equal(200, ws.UserWorkspace.ReservedBytes);
        Assert.True(ws.UserWorkspace.IsPathReserved(path));
        second.Dispose();
        Assert.Equal(0, ws.UserWorkspace.ReservedBytes);
        Assert.False(ws.UserWorkspace.HasReservedPaths);
    }

    [Fact]
    public void EnsureCanFit_IsReadOnly_DoesNotDeleteOrEvict()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var idle = manager.CreateGuestWorkspace(out var key);
        var track = manager.AddTextFile(idle, "old.mp3", new string('a', 400 * 1024));
        var orphan = Path.Combine(idle.RootPath, "orphan");
        File.WriteAllText(orphan, "keep");
        var requester = manager.CreateGuestWorkspace(out _);
        requester.EnsureCanFit(200 * 1024);
        Assert.True(manager.Instance.TryGet(key, out _));
        Assert.True(File.Exists(track.FullPath));
        Assert.True(File.Exists(orphan));
        Assert.Equal(0, requester.CommittedBytes);
        using var idleTab = idle.OpenTab();
        Assert.Throws<UserFacingException>(() => requester.EnsureCanFit(200 * 1024));
    }

    [Fact]
    public void GlobalCap_EvictionSubtractsAccountedBytes_WithoutDiskWalk()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var victim = manager.CreateGuestWorkspace(out var key);
        var track = manager.AddTextFile(victim, "gone.mp3", new string('a', 400 * 1024));
        File.Delete(track.FullPath);
        var requester = manager.CreateUserWorkspace("google:requester", out _);
        using var reservation = requester.ReserveWrite(700 * 1024);
        Assert.False(manager.Instance.TryGet(key, out _));
    }

    [Fact]
    public async Task ReserveWrite_ParallelAcrossWorkspaces_NeverExceedsGlobalCap()
    {
        using var manager = new TestWorkspaceManager(limits: new()
        {
            MaxGlobalStorageMegabytes = 1, MaxGuestStoragePercent = 100
        });
        var guests = Enumerable.Range(0, 8).Select(i => manager.CreateGuestWorkspace(out _)).ToArray();
        using var seed = guests[0].ReserveWrite(256 * 1024);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = guests.Select(async ws =>
        {
            await start.Task;
            try
            {
                return ws.ReserveWrite(256 * 1024);
            }
            catch (UserFacingException)
            {
                return null;
            }
        }).ToArray();
        start.SetResult();
        var held = await Task.WhenAll(attempts);
        try
        {
            Assert.Equal(3, held.Count(r => r is not null));
            Assert.Equal(1 << 20, guests.Sum(ws => ws.CommittedBytes));
            Assert.Equal(seed.Bytes + held.Sum(r => r?.Bytes ?? 0), guests.Sum(ws => ws.ReservedBytes));
        }
        finally
        {
            foreach (var reservation in held)
            {
                reservation?.Dispose();
            }
        }
        Assert.Equal(seed.Bytes, guests.Sum(ws => ws.ReservedBytes));
    }

    [Theory]
    [InlineData(16, 0, false)]
    [InlineData(17, 0, true)]
    [InlineData(420, 400, false)]
    [InlineData(421, 400, true)]
    [InlineData(350, 400, false)]
    public void WorkspaceAccounting_IsDrifted_Thresholds(long diskMiB, long accountedMiB, bool expected) =>
        Assert.Equal(expected, WorkspaceAccounting.IsDrifted(diskMiB << 20, accountedMiB << 20));

    [Fact]
    public void ReserveWrite_ThrowsWhenWriteWouldExceedGuestQuota()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 1));
        testWs.AddMp3StubTrack("existing.mp3", sizeBytes: 600 * 1024);

        Assert.Equal(600 * 1024, testWs.UserWorkspace.UsedBytes);
        testWs.UserWorkspace.ReserveWrite(300 * 1024).Dispose();

        var ex = Assert.Throws<UserFacingException>(() => testWs.UserWorkspace.ReserveWrite(500 * 1024));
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
        using var wsATab = wsA.OpenTab();
        var wsB = manager.CreateGuestWorkspace(out _);
        Directory.CreateDirectory(wsA.RootPath);
        var trackA = Path.Combine(wsA.RootPath, "a.mp3");
        File.WriteAllBytes(trackA, new byte[900 * 1024]);
        wsA.AudioService.AddTrack(AudioFile.FromFilePath(trackA, wsA.RootPath));

        var ex = Assert.Throws<UserFacingException>(() => wsB.ReserveWrite(300 * 1024));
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
        requester.ReserveWrite(400 * 1024).Dispose();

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
        using var expiredActiveTab = expiredActive.OpenTab();
        Directory.CreateDirectory(expiredActive.RootPath);
        var track = Path.Combine(expiredActive.RootPath, "old.mp3");
        File.WriteAllBytes(track, new byte[800 * 1024]);
        expiredActive.AudioService.AddTrack(AudioFile.FromFilePath(track, expiredActive.RootPath));

        clock.Advance(TimeSpan.FromHours(7));

        var requester = manager.CreateGuestWorkspace(out _);
        requester.ReserveWrite(400 * 1024).Dispose();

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
        Assert.Throws<UserFacingException>(() => other.EnsureCanFit(900 * 1024));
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
        Assert.Throws<UserFacingException>(() => other.ReserveWrite(150 * 1024));
        guest.ReserveWrite(150 * 1024).Dispose();
    }

    [Theory]
    [InlineData("guest")]
    [InlineData("write")]
    [InlineData("transfer")]
    public async Task SlowFolderDeletion_DoesNotBlockOtherWorkspaces(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        using var manager = new TestWorkspaceManager(limits: new()
        {
            MaxGuestWorkspacesPerIp = 1,
            MaxGlobalStorageMegabytes = 1,
            MaxGuestStoragePercent = 100
        });
        var victim = operation == "transfer"
            ? manager.CreateUserWorkspace("google:idle", out _)
            : (UserWorkspace)manager.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "192.0.2.1");
        manager.AddTextFile(victim, "old.wav", new string('a', 700 * 1024));
        var writer = manager.CreateUserWorkspace("google:writer", out _);
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        if (operation == "transfer")
        {
            manager.AddTextFile(guest, "song.wav", new string('b', 200 * 1024));
        }

        var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        manager.Instance.Folders.DeleteDirectory = path =>
        {
            if (path.StartsWith(victim.RootPath + ".deleting-", StringComparison.Ordinal))
            {
                deleting.SetResult();
                release.Wait(ct);
            }
            return StorageFileHelper.TryDeleteDirectory(path);
        };

        var first = Task.Run(async () =>
        {
            switch (operation)
            {
                case "guest":
                    manager.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "192.0.2.1");
                    break;
                case "write":
                    guest.ReserveWrite(400 * 1024).Dispose();
                    break;
                case "transfer":
                    var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(
                        guestKey, WorkspaceKey.ForUser("google:target"), ct);
                    Assert.Equal(1, result.FilesMoved);
                    break;
            }
        }, ct);

        Task second = Task.CompletedTask;
        try
        {
            await deleting.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            second = Task.Run(() =>
            {
                manager.Instance.GetOrCreate(WorkspaceKey.CreateGuest(), "198.51.100.1");
                writer.ReserveWrite(1).Dispose();
            }, ct);
            await second.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(first, second);
        }

        Assert.False(manager.Instance.TryGet(victim.WorkspaceKey, out _));
        Assert.Empty(Directory.GetDirectories(manager.Directory.RootPath, "*.deleting-*"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StoragePressure_ChecksActualFreeSpaceAfterDeletion(bool canDelete)
    {
        var freed = false;
        using var manager = new TestWorkspaceManager(
            limits: new() { MaxGlobalStorageMegabytes = 1, MinFreeDiskMegabytes = 0 },
            availableFreeSpace: _ => freed ? 1024 * 1024 : 0);
        var idle = manager.CreateGuestWorkspace(out _);
        manager.AddTextFile(idle, "old.wav", new string('a', 400 * 1024));
        var writer = manager.CreateGuestWorkspace(out _);
        manager.Instance.Folders.DeleteDirectory = path => freed = canDelete && StorageFileHelper.TryDeleteDirectory(path);

        if (canDelete)
        {
            writer.ReserveWrite(200 * 1024).Dispose();
            Assert.True(freed);
        }
        else
        {
            Assert.Throws<UserFacingException>(() => writer.ReserveWrite(200 * 1024));
        }
        Assert.Equal(0, writer.ReservedBytes);
    }

    [Fact]
    public void GlobalLimitFailure_AfterGuestEviction_DeletesFolderAndReleasesBytes()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var idle = manager.CreateGuestWorkspace(out _);
        manager.AddTextFile(idle, "old.wav", new string('a', 200 * 1024));
        var active = manager.CreateUserWorkspace("google:active", out _);
        using var held = active.ReserveWrite(700 * 1024);
        var writer = manager.CreateGuestWorkspace(out _);
        WorkspaceCloseReason? closed = null;
        idle.Closed += reason => closed = reason;

        Assert.Throws<UserFacingException>(() => writer.ReserveWrite(400 * 1024));

        Assert.Equal(WorkspaceCloseReason.Evicted, closed);
        Assert.Equal(0, writer.ReservedBytes);
        Assert.False(Directory.Exists(idle.RootPath));
        Assert.Empty(Directory.GetDirectories(manager.Directory.RootPath, "*.deleting-*"));
    }

    [Fact]
    public void GlobalPressure_EvictsIdleUserAfterGuests_KeepsUserWithTab_NeverEvictsRequester()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var idle = manager.CreateUserWorkspace("google:idle", out var idleKey);
        var active = manager.CreateUserWorkspace("google:active", out var activeKey);
        using var activeTab = active.OpenTab();
        var requester = manager.CreateGuestWorkspace(out var requesterKey);
        foreach (var ws in new[] { guest, idle, active })
        {
            manager.AddTextFile(ws, "source.wav", new string('a', 280 * 1024));
        }
        requester.ReserveWrite(200 * 1024).Dispose();
        Assert.False(manager.Instance.TryGet(guestKey, out _));
        Assert.True(manager.Instance.TryGet(idleKey, out _));
        requester.ReserveWrite(500 * 1024).Dispose();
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
        using var userWsTab = userWs.OpenTab();
        Directory.CreateDirectory(userWs.RootPath);
        var track = Path.Combine(userWs.RootPath, "user.mp3");
        File.WriteAllBytes(track, new byte[900 * 1024]);
        userWs.AudioService.AddTrack(AudioFile.FromFilePath(track, userWs.RootPath));

        clock.Advance(TimeSpan.FromHours(12));

        var guestWs = manager.CreateGuestWorkspace(out _);
        Assert.Throws<UserFacingException>(() => guestWs.ReserveWrite(300 * 1024));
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
        using var activeGuestTab = activeGuest.OpenTab();
        Directory.CreateDirectory(activeGuest.RootPath);
        var guestTrack = Path.Combine(activeGuest.RootPath, "g.mp3");
        File.WriteAllBytes(guestTrack, new byte[800 * 1024]);
        activeGuest.AudioService.AddTrack(AudioFile.FromFilePath(guestTrack, activeGuest.RootPath));

        var secondGuest = manager.CreateGuestWorkspace(out _);
        Assert.Throws<UserFacingException>(() => secondGuest.ReserveWrite(400 * 1024));

        // Signed-in users can still use the remaining global capacity reserved beyond the guest share.
        var userWs = manager.CreateUserWorkspace("google:alice", out _);
        userWs.ReserveWrite(900 * 1024).Dispose();
    }

    [Fact]
    public async Task RunJobAsync_EnforcesConfiguredTimeout()
    {
        var clock = TestClock.Create();
        using var testWs = new TestWorkspace(
            clock: clock,
            limits: TestOptions.AudioLimits(o => o.ProcessingTimeoutSeconds = 1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var jobTask = testWs.UserWorkspace.RunJobAsync(
            AudioJobKind.Processing,
            async token =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return true;
            },
            ct);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        clock.Advance(TimeSpan.FromSeconds(2));

        var ex = await Assert.ThrowsAsync<UserFacingException>(() => jobTask);
        Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReserveWrite_PreventsConcurrentWritesFromExceedingQuotaAndSupportsAdjust()
    {
        using var testWs = new TestWorkspace(limits: TestOptions.AudioLimits(o => o.GuestQuotaMegabytes = 1));
        var protectedPath = Path.Combine(testWs.RootPath, "active.wav");

        using var first = testWs.UserWorkspace.ReserveWrite(700 * 1024, protectedPath);
        Assert.Equal(700 * 1024, first.Bytes);
        Assert.True(testWs.UserWorkspace.IsPathReserved(protectedPath));

        Assert.Throws<UserFacingException>(() => testWs.UserWorkspace.ReserveWrite(400 * 1024));

        first.Adjust(0);
        Assert.True(testWs.UserWorkspace.IsPathReserved(protectedPath));

        using var second = testWs.UserWorkspace.ReserveWrite(400 * 1024);
        Assert.Equal(400 * 1024, second.Bytes);

        first.Dispose();
        Assert.False(testWs.UserWorkspace.IsPathReserved(protectedPath));
    }

    [Fact]
    public void HostFreeSpace_WriterFinishingDuringProbeCannotEscapeBothCounts()
    {
        WriteReservation? completing = null;
        using var manager = new TestWorkspaceManager(
            limits: new() { MinFreeDiskMegabytes = 0.25 },
            availableFreeSpace: _ =>
            {
                // Simulate a writer consuming its reserved space just after the OS sample.
                completing?.Dispose();
                return 1024 * 1024;
            });
        using var first = manager.CreateGuestWorkspace(out _).ReserveWrite(500 * 1024);
        completing = first;
        var second = manager.CreateGuestWorkspace(out _);
        Assert.Throws<UserFacingException>(() => second.ReserveWrite(400 * 1024));
        Assert.Equal(0, second.ReservedBytes);
    }

    [Fact]
    public void ImportReservation_ChargesLocalAndUserBudgetsOnly()
    {
        using var manager = new TestWorkspaceManager(
            limits: new() { MaxGlobalStorageMegabytes = 1, MinFreeDiskMegabytes = 0, UserQuotaMegabytes = 1 },
            availableFreeSpace: _ => 200 * 1024);
        var guest = manager.CreateGuestWorkspace(out _);
        using var guestTab = guest.OpenTab();
        manager.AddTextFile(guest, "source.wav", new string('s', 400 * 1024));
        var user = manager.CreateUserWorkspace("google:import", out _);
        var other = manager.CreateUserWorkspace("google:second", out _);
        var idle = manager.CreateUserWorkspace("google:idle", out var idleKey);
        manager.AddTextFile(idle, "old.wav", new string('i', 200 * 1024));

        using var hold = user.TryReserveForImport(400 * 1024);
        Assert.NotNull(hold);
        Assert.Equal(400 * 1024, user.CommittedBytes);
        Assert.Null(user.TryReserveForImport(700 * 1024));
        using var write = other.ReserveWrite(100 * 1024);
        Assert.True(manager.Instance.TryGet(idleKey, out _));
        using var idleTab = idle.OpenTab();
        Assert.Throws<UserFacingException>(() => other.EnsureCanFit(150 * 1024));
    }

    [Fact]
    public async Task Adoption_ConcurrentWriteDuringRegistrationDoesNotEvictIdleUser()
    {
        using var manager = new TestWorkspaceManager(limits: new() { MaxGlobalStorageMegabytes = 1 });
        var guest = manager.CreateGuestWorkspace(out var guestKey);
        var destination = manager.CreateUserWorkspace("google:import", out var userKey);
        var idle = manager.CreateUserWorkspace("google:idle", out var idleKey);
        var other = manager.CreateUserWorkspace("google:writer", out _);
        manager.AddTextFile(idle, "old.wav", new string('i', 200 * 1024));
        manager.AddTextFile(guest, "source.wav", new string('s', 400 * 1024));
        Exception? failure = null;
        var attempted = false;
        destination.Changed += () =>
        {
            if (destination.UsedBytes > 0 && !attempted)
            {
                attempted = true;
                failure = Record.Exception(() => other.ReserveWrite(100 * 1024).Dispose());
            }
        };

        var result = await manager.Instance.MoveGuestWorkspaceToUserAsync(
            guestKey, userKey, TestContext.Current.CancellationToken);
        Assert.Equal(1, result.FilesMoved);
        Assert.True(attempted);
        Assert.Null(failure);
        Assert.True(manager.Instance.TryGet(idleKey, out _));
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
        using var guestATab = guestA.OpenTab();
        var guestB = manager.CreateGuestWorkspace(out _);
        using var guestBTab = guestB.OpenTab();

        // Guest A holds an in-flight 700 KB reservation with 0 bytes written to disk yet.
        using var resA = guestA.ReserveWrite(700 * 1024);

        // Guest B's 500 KB reservation would push combined guest reservations to 1200 KB > 1024 KB.
        Assert.Throws<UserFacingException>(() => guestB.ReserveWrite(500 * 1024));

        // After Guest A releases its reservation, Guest B succeeds.
        resA.Dispose();
        using var resB = guestB.ReserveWrite(500 * 1024);
    }

    [Fact]
    public void MeasureDiskBytes_IncludesHiddenDotStagingDirectory()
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

        Assert.Equal(12 * 1024, testWs.UserWorkspace.MeasureDiskBytes());
    }
}

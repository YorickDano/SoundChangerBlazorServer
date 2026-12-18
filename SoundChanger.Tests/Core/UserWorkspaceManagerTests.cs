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
}

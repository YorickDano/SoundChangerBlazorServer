using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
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

        var wsA1 = workspaces.Manager.GetOrCreate(keyA);
        var wsA2 = workspaces.Manager.GetOrCreate(keyA);
        var wsB = workspaces.Manager.GetOrCreate(keyB);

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
        var clock = TestOptions.Clock(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var workspaces = new TestWorkspaceManager(clock);

        var idleWs = workspaces.CreateGuestWorkspace(out var idleGuestKey);
        var activeWs = workspaces.CreateGuestWorkspace(out var activeGuestKey);
        activeWs.OnTabOpened();

        workspaces.SeedTextFile(idleWs, "track.wav", "idle");
        workspaces.SeedTextFile(activeWs, "active.wav", "active");

        clock.Advance(TimeSpan.FromHours(3));

        var removed = await workspaces.Manager.RemoveInactiveWorkspacesAsync(
            TimeSpan.FromHours(2),
            TimeSpan.FromHours(12),
            TestContext.Current.CancellationToken);

        Assert.Equal(1, removed);
        Assert.False(workspaces.Manager.TryGet(idleGuestKey, out _));
        Assert.False(Directory.Exists(idleWs.RootPath));

        Assert.True(workspaces.Manager.TryGet(activeGuestKey, out _));
        Assert.True(Directory.Exists(activeWs.RootPath));
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_MovesFilesIntoUserWorkspaceAndDeletesGuestDir()
    {
        using var workspaces = new TestWorkspaceManager();
        var guestWs = workspaces.CreateGuestWorkspace(out var guestKey);
        var userKey = WorkspaceKey.ForUser("google:alice");
        workspaces.SeedWaveTrack(guestWs, "song.wav", seconds: 1.0);

        await workspaces.Manager.MoveGuestWorkspaceToUserAsync(guestKey, userKey, TestContext.Current.CancellationToken);

        Assert.False(workspaces.Manager.TryGet(guestKey, out _));
        Assert.False(Directory.Exists(guestWs.RootPath));

        var userWs = workspaces.Manager.GetOrCreate(userKey);
        var adopted = Assert.Single(userWs.AudioService.GetList());
        Assert.Equal("song", adopted.FileName);
        Assert.Equal(userWs.RootPath, adopted.WWWRootPath);
        Assert.True(File.Exists(adopted.FilePath));
        Assert.Equal("/media/song.wav", adopted.AudioUrl);
    }

    [Fact]
    public async Task MoveGuestWorkspaceToUserAsync_ResolvesFilenameCollisionsWithoutOverwritingUserTrack()
    {
        using var workspaces = new TestWorkspaceManager();
        var userWs = workspaces.CreateUserWorkspace("google:bob", out var userKey);
        var guestWs = workspaces.CreateGuestWorkspace(out var guestKey);

        var existing = workspaces.SeedTextFile(userWs, "song.mp3", "user-original");
        workspaces.SeedTextFile(guestWs, "song.mp3", "guest-upload");

        await workspaces.Manager.MoveGuestWorkspaceToUserAsync(guestKey, userKey, TestContext.Current.CancellationToken);

        var files = userWs.AudioService.GetList();
        Assert.Equal(2, files.Count);
        Assert.Equal("user-original", File.ReadAllText(existing.FilePath));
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
        var guestTrack = workspaces.SeedTextFile(guestWs, "playing.mp3", "streaming-audio");

        // Hold an open read-shared handle to simulate active browser playback during sign-in.
        await using (var _ = new FileStream(guestTrack.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await workspaces.Manager.MoveGuestWorkspaceToUserAsync(guestKey, userKey, TestContext.Current.CancellationToken);
        }

        var userWs = workspaces.Manager.GetOrCreate(userKey);
        var adopted = Assert.Single(userWs.AudioService.GetList());
        Assert.True(File.Exists(adopted.FilePath));
        Assert.Equal("streaming-audio", File.ReadAllText(adopted.FilePath));
    }
}

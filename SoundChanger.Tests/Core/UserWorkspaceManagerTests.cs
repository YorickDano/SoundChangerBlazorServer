using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.TestHelpers;

namespace SoundChanger.Tests.Core;

public class UserWorkspaceManagerTests
{
    [Fact]
    public void GetOrCreate_IsolatesDifferentKeysAndSharesSameKey()
    {
        using var temp = new TempDirectory();
        using var manager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = temp.Path },
            new StubDownloader());

        var keyA = WorkspaceKey.CreateGuest();
        var keyB = WorkspaceKey.CreateGuest();

        var wsA1 = manager.GetOrCreate(keyA);
        var wsA2 = manager.GetOrCreate(keyA);
        var wsB = manager.GetOrCreate(keyB);

        Assert.Same(wsA1, wsA2);
        Assert.Same(wsA1.AudioService, wsA2.AudioService);
        Assert.NotSame(wsA1, wsB);
        Assert.NotSame(wsA1.AudioService, wsB.AudioService);
        Assert.NotEqual(wsA1.RootPath, wsB.RootPath);

        // Lazy directory creation: merely getting a workspace does not create folders on disk.
        Assert.False(Directory.Exists(wsA1.RootPath));
    }

    [Fact]
    public async Task EvictIdleWorkspacesAsync_SkipsActiveCircuitsAndDeletesIdleDirectories()
    {
        using var temp = new TempDirectory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var manager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = temp.Path },
            new StubDownloader(),
            clock);

        var idleGuestKey = WorkspaceKey.CreateGuest();
        var activeGuestKey = WorkspaceKey.CreateGuest();

        var idleWs = manager.GetOrCreate(idleGuestKey);
        var activeWs = manager.GetOrCreate(activeGuestKey);
        activeWs.EnterCircuit();

        Directory.CreateDirectory(idleWs.RootPath);
        File.WriteAllText(Path.Combine(idleWs.RootPath, "track.wav"), "idle");
        Directory.CreateDirectory(activeWs.RootPath);
        File.WriteAllText(Path.Combine(activeWs.RootPath, "active.wav"), "active");

        clock.Advance(TimeSpan.FromHours(3));

        var evicted = await manager.EvictIdleWorkspacesAsync(
            TimeSpan.FromHours(2),
            TimeSpan.FromHours(12),
            TestContext.Current.CancellationToken);

        Assert.Equal(1, evicted);
        Assert.False(manager.TryGet(idleGuestKey, out _));
        Assert.False(Directory.Exists(idleWs.RootPath));

        Assert.True(manager.TryGet(activeGuestKey, out _));
        Assert.True(Directory.Exists(activeWs.RootPath));
    }

    [Fact]
    public async Task AdoptGuestWorkspaceAsync_MovesFilesIntoUserWorkspaceAndDeletesGuestDir()
    {
        using var temp = new TempDirectory();
        using var manager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = temp.Path },
            new StubDownloader());

        var guestKey = WorkspaceKey.CreateGuest();
        var userKey = WorkspaceKey.ForUser("google:alice");

        var guestWs = manager.GetOrCreate(guestKey);
        Directory.CreateDirectory(guestWs.RootPath);
        var guestFilePath = AudioTestData.CreateWave(guestWs.RootPath, "song.wav", seconds: 1.0);
        guestWs.AudioService.AddAudio(AudioFile.Init(guestFilePath, guestWs.RootPath));

        await manager.AdoptGuestWorkspaceAsync(guestKey, userKey, TestContext.Current.CancellationToken);

        Assert.False(manager.TryGet(guestKey, out _));
        Assert.False(Directory.Exists(guestWs.RootPath));

        var userWs = manager.GetOrCreate(userKey);
        var adopted = Assert.Single(userWs.AudioService.GetList());
        Assert.Equal("song", adopted.FileName);
        Assert.Equal(userWs.RootPath, adopted.WWWRootPath);
        Assert.True(File.Exists(adopted.FilePath));
        Assert.Equal("/media/song.wav", adopted.AudioUrl);
    }

    [Fact]
    public async Task AdoptGuestWorkspaceAsync_ResolvesFilenameCollisionsWithoutOverwritingUserTrack()
    {
        using var temp = new TempDirectory();
        using var manager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = temp.Path },
            new StubDownloader());

        var guestKey = WorkspaceKey.CreateGuest();
        var userKey = WorkspaceKey.ForUser("google:bob");

        var userWs = manager.GetOrCreate(userKey);
        Directory.CreateDirectory(userWs.RootPath);
        var existingPath = Path.Combine(userWs.RootPath, "song.mp3");
        File.WriteAllText(existingPath, "user-original");
        userWs.AudioService.AddAudio(AudioFile.Init(existingPath, userWs.RootPath));

        var guestWs = manager.GetOrCreate(guestKey);
        Directory.CreateDirectory(guestWs.RootPath);
        var guestPath = Path.Combine(guestWs.RootPath, "song.mp3");
        File.WriteAllText(guestPath, "guest-upload");
        guestWs.AudioService.AddAudio(AudioFile.Init(guestPath, guestWs.RootPath));

        await manager.AdoptGuestWorkspaceAsync(guestKey, userKey, TestContext.Current.CancellationToken);

        var files = userWs.AudioService.GetList();
        Assert.Equal(2, files.Count);
        Assert.Equal("user-original", File.ReadAllText(existingPath));
        var renamedPath = Path.Combine(userWs.RootPath, "song_2.mp3");
        Assert.True(File.Exists(renamedPath));
        Assert.Equal("guest-upload", File.ReadAllText(renamedPath));
        Assert.False(Directory.Exists(guestWs.RootPath));
    }

    [Fact]
    public async Task AdoptGuestWorkspaceAsync_MigratesReadSharedStreamingFileWithoutDataLoss()
    {
        using var temp = new TempDirectory();
        using var manager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = temp.Path },
            new StubDownloader());

        var guestKey = WorkspaceKey.CreateGuest();
        var userKey = WorkspaceKey.ForUser("google:streamer");

        var guestWs = manager.GetOrCreate(guestKey);
        Directory.CreateDirectory(guestWs.RootPath);
        var guestPath = Path.Combine(guestWs.RootPath, "playing.mp3");
        File.WriteAllText(guestPath, "streaming-audio");
        guestWs.AudioService.AddAudio(AudioFile.Init(guestPath, guestWs.RootPath));

        // Hold an open read-shared handle to simulate active browser playback during sign-in.
        await using (var playbackStream = new FileStream(guestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await manager.AdoptGuestWorkspaceAsync(guestKey, userKey, TestContext.Current.CancellationToken);
        }

        var userWs = manager.GetOrCreate(userKey);
        var adopted = Assert.Single(userWs.AudioService.GetList());
        Assert.True(File.Exists(adopted.FilePath));
        Assert.Equal("streaming-audio", File.ReadAllText(adopted.FilePath));
    }

    private sealed class StubDownloader : IYoutubeDownloader
    {
        public Task<(YoutubeVideo Video, string Path)> Download(
            string videoId, string outputDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult((new YoutubeVideo(), string.Empty));

        public Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubeVideo { Id = id });

        public Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
            string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IEnumerable<YoutubeVideo>>([]);

        public Task<YoutubePlaylist> GetPlaylistAsync(
            string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new YoutubePlaylist());
    }
}

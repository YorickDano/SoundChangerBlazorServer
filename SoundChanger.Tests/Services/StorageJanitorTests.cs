using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

public class StorageJanitorTests
{
    [Fact]
    public async Task RunSweepAsync_DeletesStaleWorkspaceOrphansAndStaleTempWavsOnly()
    {
        using var rootDir = new TempDirectory();
        using var tempDir = new TempDirectory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
        var limits = new AudioLimitsOptions
        {
            UnreferencedFileTtlMinutes = 60,
            ProcessingTimeoutSeconds = 900 // TempFileMaxAge = ProcessingTimeout * 2 = 30 min
        };

        using var manager = new UserWorkspaceManager(
            new AudioStorageOptions { RootPath = rootDir.Path },
            new NullYoutubeDownloader(),
            clock,
            limits);

        var workspace = manager.GetOrCreate(WorkspaceKey.CreateGuest());
        Directory.CreateDirectory(workspace.RootPath);

        var staleWorkspaceFile = Path.Combine(workspace.RootPath, "orphan.mp3");
        File.WriteAllBytes(staleWorkspaceFile, new byte[2048]);
        File.SetLastWriteTimeUtc(staleWorkspaceFile, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(2));

        var staleTempWav = tempDir.File("soundchanger-old123.wav");
        var freshTempWav = tempDir.File("soundchanger-new456.wav");
        var unrelatedTemp = tempDir.File("other-app.wav");

        File.WriteAllBytes(staleTempWav, new byte[4096]);
        File.WriteAllBytes(freshTempWav, new byte[4096]);
        File.WriteAllBytes(unrelatedTemp, new byte[4096]);

        File.SetLastWriteTimeUtc(staleTempWav, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(1));
        File.SetLastWriteTimeUtc(freshTempWav, clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(5));
        File.SetLastWriteTimeUtc(unrelatedTemp, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(5));

        var sweeper = new TempAudioFileSweeper(limits, clock, tempDir.Path);
        using var janitor = new StorageJanitor(manager, sweeper, limits, clock);
        var swept = await janitor.RunSweepAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, swept.FilesRemoved);
        Assert.Equal(6144, swept.BytesFreed);
        Assert.False(File.Exists(staleWorkspaceFile));
        Assert.False(File.Exists(staleTempWav));
        Assert.True(File.Exists(freshTempWav));
        Assert.True(File.Exists(unrelatedTemp));
    }

    [Fact]
    public async Task ClearService_StartupCleanup_RemovesStaleSoundChangerTempWavs()
    {
        using var rootDir = new TempDirectory();
        using var tempDir = new TempDirectory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
        var limits = new AudioLimitsOptions { ProcessingTimeoutSeconds = 900 };

        var staleTempWav = tempDir.File("soundchanger-input-abc.wav");
        var unrelatedTemp = tempDir.File("keep-me.wav");
        File.WriteAllBytes(staleTempWav, new byte[1024]);
        File.WriteAllBytes(unrelatedTemp, new byte[1024]);
        File.SetLastWriteTimeUtc(staleTempWav, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(2));
        File.SetLastWriteTimeUtc(unrelatedTemp, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(2));

        var sweeper = new TempAudioFileSweeper(limits, clock, tempDir.Path);
        var clearService = new ClearService(
            new AudioStorageOptions { RootPath = rootDir.Path },
            sweeper);

        await clearService.ClearFiles();

        Assert.False(File.Exists(staleTempWav));
        Assert.True(File.Exists(unrelatedTemp));
    }
}

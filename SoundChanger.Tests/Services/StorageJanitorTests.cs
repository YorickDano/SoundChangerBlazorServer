using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class StorageJanitorTests
{
    [Fact]
    public async Task RunSweepAsync_DeletesStaleWorkspaceOrphansAndStaleTempWavsOnly()
    {
        using var tempDir = new TestDirectory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
        var limits = TestOptions.AudioLimits(o =>
        {
            o.UnreferencedFileTtlMinutes = 60;
            o.ProcessingTimeoutSeconds = 900; // TempFileMaxAge = ProcessingTimeout * 2 = 30 min
        });

        using var manager = new TestWorkspaceManager(clock: clock, limits: limits);
        var workspace = manager.CreateGuestWorkspace(out _);
        Directory.CreateDirectory(workspace.RootPath);

        var staleWorkspaceFile = Path.Combine(workspace.RootPath, "orphan.mp3");
        File.WriteAllBytes(staleWorkspaceFile, new byte[2048]);
        File.SetLastWriteTimeUtc(staleWorkspaceFile, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(2));

        var staleTempWav = tempDir.WriteBytes("soundchanger-old123.wav", new byte[4096]);
        var freshTempWav = tempDir.WriteBytes("soundchanger-new456.wav", new byte[4096]);
        var unrelatedTemp = tempDir.WriteBytes("other-app.wav", new byte[4096]);

        File.SetLastWriteTimeUtc(staleTempWav, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(1));
        File.SetLastWriteTimeUtc(freshTempWav, clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(5));
        File.SetLastWriteTimeUtc(unrelatedTemp, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(5));

        var sweeper = new TempAudioFileSweeper(limits, clock, tempDir.Path);
        using var janitor = new StorageJanitor(manager.Manager, sweeper, limits, clock);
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
        using var rootDir = new TestDirectory();
        using var tempDir = new TestDirectory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
        var limits = TestOptions.AudioLimits(o => o.ProcessingTimeoutSeconds = 900);

        var staleTempWav = tempDir.WriteBytes("soundchanger-input-abc.wav", new byte[1024]);
        var unrelatedTemp = tempDir.WriteBytes("keep-me.wav", new byte[1024]);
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

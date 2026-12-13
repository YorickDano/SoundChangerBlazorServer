using Microsoft.Extensions.Time.Testing;
using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class AudioCleanerTests
{
    [Fact]
    public async Task CleanOnStartupAsync_DeletesTopLevelFilesAndWorkspaceSubdirectories()
    {
        using var dir = new TestDirectory();
        var topLevelFile = dir.WriteText("legacy.mp3", "legacy");
        var workspaceDir = dir.SubDirectory("g_testworkspace12345");
        File.WriteAllText(Path.Combine(workspaceDir, "track.wav"), "nested");

        var cleaner = new AudioCleaner(new AudioStorageOptions { RootPath = dir.RootPath });
        await cleaner.CleanOnStartupAsync(TestContext.Current.CancellationToken);

        Assert.True(Directory.Exists(dir.RootPath));
        Assert.False(File.Exists(topLevelFile));
        Assert.False(Directory.Exists(workspaceDir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir.RootPath));
    }

    [Fact]
    public async Task CleanOnStartupAsync_DeletesExpiredTempWavsAndKeepsUnrelatedFiles()
    {
        using var rootDir = new TestDirectory();
        using var tempDir = new TestDirectory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
        var limits = TestOptions.AudioLimits(o => o.ProcessingTimeoutSeconds = 900);

        var staleTempWav = tempDir.WriteBytes("soundchanger-input-abc.wav", new byte[1024]);
        var unrelatedTemp = tempDir.WriteBytes("keep-me.wav", new byte[1024]);
        File.SetLastWriteTimeUtc(staleTempWav, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(2));
        File.SetLastWriteTimeUtc(unrelatedTemp, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(2));

        var cleaner = new AudioCleaner(
            new AudioStorageOptions { RootPath = rootDir.RootPath },
            limits,
            clock,
            tempDirectory: tempDir.RootPath);

        await cleaner.CleanOnStartupAsync(TestContext.Current.CancellationToken);

        Assert.False(File.Exists(staleTempWav));
        Assert.True(File.Exists(unrelatedTemp));
    }
}

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Services.Interfaces;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class StorageCleanupWorkerTests
{
    [Fact]
    public async Task RunCleanupAsync_DeletesStaleWorkspaceUnusedFilesAndExpiredTempWavsOnly()
    {
        using var rootDir = new TestDirectory();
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

        var cleaner = new AudioCleaner(
            new AudioStorageOptions { RootPath = rootDir.RootPath },
            limits,
            clock,
            tempDirectory: tempDir.RootPath);
        using var worker = new StorageCleanupWorker(
            manager.Instance,
            cleaner,
            Options.Create(TestOptions.Workspace()),
            limits,
            clock);

        var summary = await worker.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, summary.UnusedFilesRemoved);
        Assert.Equal(1, summary.ExpiredTempFilesRemoved);
        Assert.Equal(6144, summary.BytesFreed);
        Assert.False(File.Exists(staleWorkspaceFile));
        Assert.False(File.Exists(staleTempWav));
        Assert.True(File.Exists(freshTempWav));
        Assert.True(File.Exists(unrelatedTemp));
    }

    [Fact]
    public async Task ExecuteAsync_RunsCleanupDeterministicallyOnEachTimerTick()
    {
        var clock = new ObservableFakeTimeProvider();
        var passCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspaceManager = Substitute.For<IUserWorkspaceManager>();
        var audioCleaner = Substitute.For<IAudioCleaner>();

        workspaceManager
            .RemoveInactiveWorkspacesAsync(Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1));
        workspaceManager
            .DeleteOrphanedDirectoriesAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(2));
        workspaceManager
            .DeleteUnusedFilesAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new FileCleanupResult(3, 1024)));
        audioCleaner
            .DeleteExpiredTempFiles(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                passCompleted.TrySetResult();
                return new FileCleanupResult(1, 512);
            });

        var workspaceOptions = TestOptions.Workspace(o =>
        {
            o.GuestIdleTimeoutMinutes = 60;
            o.UserIdleTimeoutMinutes = 360;
        });
        var limits = TestOptions.AudioLimits(o =>
        {
            o.StorageCleanupIntervalMinutes = 10;
            o.UnreferencedFileTtlMinutes = 90;
        });

        using var worker = new StorageCleanupWorker(
            workspaceManager,
            audioCleaner,
            Options.Create(workspaceOptions),
            limits,
            clock);

        var ct = TestContext.Current.CancellationToken;
        await worker.StartAsync(ct);
        await clock.WaitForTimerRegistrationAsync(ct);

        clock.Advance(TimeSpan.FromMinutes(10));
        await passCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        await worker.StopAsync(ct);

        await workspaceManager.Received(1).RemoveInactiveWorkspacesAsync(
            TimeSpan.FromMinutes(60),
            TimeSpan.FromMinutes(360),
            Arg.Any<CancellationToken>());
        await workspaceManager.Received(1).DeleteOrphanedDirectoriesAsync(
            TimeSpan.FromMinutes(60),
            Arg.Any<CancellationToken>());
        await workspaceManager.Received(1).DeleteUnusedFilesAsync(
            TimeSpan.FromMinutes(90),
            Arg.Any<CancellationToken>());
        audioCleaner.Received(1).DeleteExpiredTempFiles(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunCleanupAsync_SwallowsTransientExceptionsWithoutCrashingWorker()
    {
        var workspaceManager = Substitute.For<IUserWorkspaceManager>();
        var audioCleaner = Substitute.For<IAudioCleaner>();
        workspaceManager
            .RemoveInactiveWorkspacesAsync(Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("disk busy"));
        workspaceManager
            .DeleteUnusedFilesAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(default(FileCleanupResult)));

        using var worker = new StorageCleanupWorker(
            workspaceManager,
            audioCleaner,
            Options.Create(TestOptions.Workspace()),
            TestOptions.AudioLimits(),
            TestClock.Create());

        var exception = await Record.ExceptionAsync(() =>
            worker.RunCleanupAsync(TestContext.Current.CancellationToken));

        Assert.Null(exception);
        audioCleaner.Received(1).DeleteExpiredTempFiles(Arg.Any<CancellationToken>());
    }
}

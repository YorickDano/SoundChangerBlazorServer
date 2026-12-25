using Microsoft.Extensions.Logging.Abstractions;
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

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class StorageCleanupWorkerTests
{
    [Fact]
    public async Task CleanOnStartupAsync_DeletesOnlyWorkspaceSubdirectoriesAndPreservesOtherEntries()
    {
        using var dir = new TestDirectory();
        var dbFile = dir.WriteText("youtube-cache.db", "sqlite-db");
        var keysDir = dir.SubDirectory("DataProtectionKeys");
        var keyFile = Path.Combine(keysDir, "key.xml");
        File.WriteAllText(keyFile, "<key />");

        var workspaceDir = dir.SubDirectory("g_testworkspace12345");
        File.WriteAllText(Path.Combine(workspaceDir, "track.wav"), "nested");

        var workspaceManager = Substitute.For<IUserWorkspaceManager>();
        using var worker = new StorageCleanupWorker(
            new AudioStorageOptions { RootPath = dir.RootPath },
            workspaceManager,
            Options.Create(TestOptions.Workspace()),
            TestOptions.AudioLimits(),
            TestClock.Create(),
            NullLogger<StorageCleanupWorker>.Instance);

        await worker.CleanOnStartupAsync(TestContext.Current.CancellationToken);

        Assert.True(Directory.Exists(dir.RootPath));
        Assert.False(Directory.Exists(workspaceDir));
        Assert.True(File.Exists(dbFile));
        Assert.True(File.Exists(keyFile));
    }

    [Fact]
    public async Task RunCleanupAsync_DeletesStaleWorkspaceUnusedFiles()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
        var limits = TestOptions.AudioLimits(o => o.UnreferencedFileTtlMinutes = 60);

        using var manager = new TestWorkspaceManager(clock: clock, limits: limits);
        var workspace = manager.CreateGuestWorkspace(out _);
        Directory.CreateDirectory(workspace.RootPath);

        var staleWorkspaceFile = Path.Combine(workspace.RootPath, "orphan.mp3");
        File.WriteAllBytes(staleWorkspaceFile, new byte[2048]);
        File.SetLastWriteTimeUtc(staleWorkspaceFile, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(2));

        using var worker = new StorageCleanupWorker(
            new AudioStorageOptions { RootPath = manager.Directory.RootPath },
            manager.Instance,
            Options.Create(TestOptions.Workspace()),
            limits,
            clock,
            NullLogger<StorageCleanupWorker>.Instance);

        await worker.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.False(File.Exists(staleWorkspaceFile));
    }

    [Fact]
    public async Task ExecuteAsync_RunsStartupCleanupAndPeriodicTicksDeterministically()
    {
        using var rootDir = new TestDirectory();
        var staleStartupWs = rootDir.SubDirectory("g_oldworkspace12345");
        File.WriteAllText(Path.Combine(staleStartupWs, "stale.mp3"), "old");

        var clock = new ObservableFakeTimeProvider();
        var passCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspaceManager = Substitute.For<IUserWorkspaceManager>();

        workspaceManager
            .RemoveInactiveWorkspacesAsync(Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1));
        workspaceManager
            .DeleteOrphanedDirectoriesAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(2));
        workspaceManager
            .DeleteUnusedFilesAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                passCompleted.TrySetResult();
                return Task.FromResult(new FileCleanupResult(3, 1024));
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
            new AudioStorageOptions { RootPath = rootDir.RootPath },
            workspaceManager,
            Options.Create(workspaceOptions),
            limits,
            clock,
            NullLogger<StorageCleanupWorker>.Instance);

        var ct = TestContext.Current.CancellationToken;
        await worker.StartAsync(ct);
        Assert.False(Directory.Exists(staleStartupWs));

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
    }

    [Fact]
    public async Task RunCleanupAsync_SwallowsTransientExceptionsWithoutCrashingWorker()
    {
        using var rootDir = new TestDirectory();
        var workspaceManager = Substitute.For<IUserWorkspaceManager>();
        workspaceManager
            .RemoveInactiveWorkspacesAsync(Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("disk busy"));
        workspaceManager
            .DeleteUnusedFilesAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(default(FileCleanupResult)));

        using var worker = new StorageCleanupWorker(
            new AudioStorageOptions { RootPath = rootDir.RootPath },
            workspaceManager,
            Options.Create(TestOptions.Workspace()),
            TestOptions.AudioLimits(),
            TestClock.Create(),
            NullLogger<StorageCleanupWorker>.Instance);

        var exception = await Record.ExceptionAsync(() =>
            worker.RunCleanupAsync(TestContext.Current.CancellationToken));

        Assert.Null(exception);
        await workspaceManager.Received(1).DeleteUnusedFilesAsync(
            Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StartAsync_SecondInstanceOnSameRoot_FailsFast_FirstKeepsDirectories()
    {
        using var rootDir = new TestDirectory();
        var workspaceManager = Substitute.For<IUserWorkspaceManager>();
        var ct = TestContext.Current.CancellationToken;

        using var first = new StorageCleanupWorker(
            new AudioStorageOptions { RootPath = rootDir.RootPath },
            workspaceManager,
            Options.Create(TestOptions.Workspace()),
            TestOptions.AudioLimits(),
            TestClock.Create(),
            NullLogger<StorageCleanupWorker>.Instance);

        await first.StartAsync(ct);

        var liveWorkspaceDir = rootDir.SubDirectory("g_liveworkspace12345");
        var liveTrackPath = Path.Combine(liveWorkspaceDir, "active.mp3");
        File.WriteAllText(liveTrackPath, "live-audio");

        using var second = new StorageCleanupWorker(
            new AudioStorageOptions { RootPath = rootDir.RootPath },
            workspaceManager,
            Options.Create(TestOptions.Workspace()),
            TestOptions.AudioLimits(),
            TestClock.Create(),
            NullLogger<StorageCleanupWorker>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => second.StartAsync(ct));
        Assert.Contains("already used by another SoundChanger instance", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(liveWorkspaceDir));
        Assert.True(File.Exists(liveTrackPath));

        await first.StopAsync(ct);
    }
}

using Microsoft.Extensions.DependencyInjection;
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
using SoundChanger.Tests.Testing.Harnesses;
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
        using var services = WorkerServices(dir, workspaceManager);
        var worker = services.GetRequiredService<StorageCleanupWorker>();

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

        using var services = WorkerServices(manager.Directory, manager.Instance, clock, limits);
        var worker = services.GetRequiredService<StorageCleanupWorker>();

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

        using var services = WorkerServices(rootDir, workspaceManager, clock, limits, workspaceOptions);
        var worker = services.GetRequiredService<StorageCleanupWorker>();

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

        using var services = WorkerServices(rootDir, workspaceManager);
        var worker = services.GetRequiredService<StorageCleanupWorker>();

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

        using var services = WorkerServices(rootDir, workspaceManager);
        var first = services.GetRequiredService<StorageCleanupWorker>();

        await first.StartAsync(ct);

        var liveWorkspaceDir = rootDir.SubDirectory("g_liveworkspace12345");
        var liveTrackPath = Path.Combine(liveWorkspaceDir, "active.mp3");
        File.WriteAllText(liveTrackPath, "live-audio");

        var second = services.GetRequiredService<StorageCleanupWorker>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => second.StartAsync(ct));
        Assert.Contains("already used by another SoundChanger instance", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(liveWorkspaceDir));
        Assert.True(File.Exists(liveTrackPath));

        await first.StopAsync(ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartAsync_OpenFile_NeverServesAPreviousWorkspace_AndReleasesLock(bool detached)
    {
        using var root = new TestDirectory();
        var key = WorkspaceKey.CreateGuest();
        var directory = detached ? $"{key}.deleting-{Guid.NewGuid():N}" : key;
        var path = root.WriteText(Path.Combine(directory, "old.wav"), "old");
        using var services = WorkerServices(root, Substitute.For<IUserWorkspaceManager>());
        var ct = TestContext.Current.CancellationToken;
        var first = services.GetRequiredService<StorageCleanupWorker>();

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // Windows blocks deletion of this open file. Unix can unlink it safely.
            if (OperatingSystem.IsWindows() && !detached)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => first.StartAsync(ct));
                Assert.Contains("Could not clear a previous audio workspace", error.Message);
            }
            else
            {
                await first.StartAsync(ct);
                Assert.False(File.Exists(Path.Combine(root.RootPath, key, "old.wav")));
                await first.StopAsync(ct);
            }
        }

        var retry = services.GetRequiredService<StorageCleanupWorker>();
        await retry.StartAsync(ct);
        Assert.False(File.Exists(path));
        await retry.StopAsync(ct);
    }

    private static TestServiceContainer WorkerServices(
        TestDirectory root,
        IUserWorkspaceManager manager,
        FakeTimeProvider? clock = null,
        AudioLimitsOptions? limits = null,
        WorkspaceOptions? settings = null)
    {
        var services = new TestServiceContainer(clock, limits);
        services.Replace(manager);
        services.Replace(new AudioStorageOptions { RootPath = root.RootPath });
        if (settings is not null)
        {
            services.Replace(Options.Create(settings));
        }

        return services.ConfigureServices(collection => collection.AddTransient<StorageCleanupWorker>());
    }
}

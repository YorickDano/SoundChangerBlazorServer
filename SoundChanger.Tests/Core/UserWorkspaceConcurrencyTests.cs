using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Core;

public class UserWorkspaceConcurrencyTests
{
    [Fact]
    public async Task GetOrCreate_ParallelSameGuestKey_CreatesExactlyOneWorkspace()
    {
        using var manager = new TestWorkspaceManager();
        var guestKey = WorkspaceKey.CreateGuest();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var tasks = Enumerable.Range(0, 64).Select(_ => Task.Run(async () =>
        {
            await gate.Task.WaitAsync(ct);
            return manager.Instance.GetOrCreate(guestKey, "198.51.100.10");
        }, ct)).ToArray();

        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        var expected = results[0];
        Assert.All(results, ws => Assert.Same(expected, ws));
    }

    [Fact]
    public async Task GetOrCreate_ParallelDistinctGuestsSameIp_NeverExceedsPerIpCap()
    {
        const int perIpCap = 3;
        const string sharedIp = "198.51.100.42";
        var limits = TestOptions.AudioLimits(o => o.MaxGuestWorkspacesPerIp = perIpCap);
        using var manager = new TestWorkspaceManager(limits: limits);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;
        var openTabs = new System.Collections.Concurrent.ConcurrentBag<IDisposable>();
        var rejections = 0;

        try
        {
            var tasks = Enumerable.Range(0, 50).Select(_ => Task.Run(async () =>
            {
                var key = WorkspaceKey.CreateGuest();
                await gate.Task.WaitAsync(ct);
                try
                {
                    var ws = manager.Instance.GetOrCreate(key, sharedIp);
                    openTabs.Add(ws.OpenTab());
                }
                catch (UserFacingException)
                {
                    Interlocked.Increment(ref rejections);
                }
            }, ct)).ToArray();

            gate.SetResult();
            await Task.WhenAll(tasks);

            int liveForIp;
            lock (manager.Instance.RegistryLock)
            {
                liveForIp = manager.Instance.All.Count(ws =>
                    !ws.IsClosed && string.Equals(ws.OwnerClientIp, sharedIp, StringComparison.Ordinal));
            }

            Assert.InRange(liveForIp, 1, perIpCap);
            Assert.True(rejections > 0);
        }
        finally
        {
            foreach (var tab in openTabs)
            {
                tab.Dispose();
            }
        }
    }

    [Fact]
    public async Task ReserveWrite_ParallelAcrossWorkspaces_NeverExceedsGlobalCap()
    {
        const int globalCapBytes = 1024 * 1024;
        const int reservationSize = 600 * 1024;
        var limits = TestOptions.AudioLimits(o =>
        {
            o.GuestQuotaMegabytes = 1;
            o.MaxGlobalStorageMegabytes = 1;
            o.MaxGuestStoragePercent = 100;
            o.MaxUserStoragePercent = 100;
        });
        using var manager = new TestWorkspaceManager(limits: limits);
        var workspaces = Enumerable.Range(0, 8)
            .Select(i => manager.CreateGuestWorkspace(out _))
            .ToArray();
        var tabs = workspaces.Select(ws => ws.OpenTab()).ToArray();

        long heldBytes = 0;
        long peakHeldBytes = 0;
        var succeeded = 0;
        var rejected = 0;
        var heldFirst = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRejection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        try
        {
            var tasks = workspaces.SelectMany(ws => Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
            {
                await gate.Task.WaitAsync(ct);
                try
                {
                    using var reservation = ws.ReserveWrite(reservationSize);
                    var current = Interlocked.Add(ref heldBytes, reservation.Bytes);
                    UpdateMax(ref peakHeldBytes, current);
                    Assert.True(current <= globalCapBytes, $"Global cap exceeded: {current} > {globalCapBytes}.");
                    Interlocked.Increment(ref succeeded);
                    if (Interlocked.CompareExchange(ref heldFirst, 1, 0) == 0)
                    {
                        // Hold the first reservation until another concurrent task hits the cap.
                        await firstRejection.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    }
                    else
                    {
                        await Task.Yield();
                    }

                    Interlocked.Add(ref heldBytes, -reservation.Bytes);
                }
                catch (UserFacingException)
                {
                    Interlocked.Increment(ref rejected);
                    firstRejection.TrySetResult();
                }
            }, ct))).ToArray();

            gate.SetResult();
            await Task.WhenAll(tasks);

            Assert.Equal(0, Volatile.Read(ref heldBytes));
            Assert.True(peakHeldBytes <= globalCapBytes);
            Assert.True(succeeded > 0);
            Assert.True(rejected > 0);
        }
        finally
        {
            foreach (var tab in tabs)
            {
                tab.Dispose();
            }
        }
    }

    [Fact]
    public async Task DeleteUnusedFiles_RacingWithReserveWrite_NeverDeletesReservedPath()
    {
        using var manager = new TestWorkspaceManager();
        var ws = manager.CreateGuestWorkspace(out _);
        Directory.CreateDirectory(ws.RootPath);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopCleaner = new CancellationTokenSource();
        var ct = TestContext.Current.CancellationToken;

        var cleanerTask = Task.Run(async () =>
        {
            await gate.Task.WaitAsync(ct);
            while (!stopCleaner.IsCancellationRequested)
            {
                ws.DeleteUnusedFiles(TimeSpan.Zero);
            }
        }, ct);

        var writerTask = Task.Run(async () =>
        {
            await gate.Task.WaitAsync(ct);
            for (var i = 0; i < 40; i++)
            {
                var target = Path.Combine(ws.RootPath, $"reserved-{i}.wav");
                using (ws.ReserveWrite(1024, target))
                {
                    File.WriteAllBytes(target, new byte[1024]);
                    File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-2));
                    Assert.True(File.Exists(target), $"Reserved path '{target}' was deleted while reserved.");
                    await Task.Yield();
                    Assert.True(File.Exists(target), $"Reserved path '{target}' disappeared before reservation release.");
                }
            }
        }, ct);

        gate.SetResult();
        try
        {
            await writerTask;
        }
        finally
        {
            await stopCleaner.CancelAsync();
            await cleanerTask;
        }

        // After reservations are released, cleanup deletes the unreferenced files.
        ws.DeleteUnusedFiles(TimeSpan.Zero);
        Assert.Empty(Directory.GetFiles(ws.RootPath, "reserved-*.wav"));
    }

    private static void UpdateMax(ref long target, long candidate)
    {
        long initial;
        while (candidate > (initial = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, candidate, initial) == initial)
            {
                break;
            }
        }
    }
}

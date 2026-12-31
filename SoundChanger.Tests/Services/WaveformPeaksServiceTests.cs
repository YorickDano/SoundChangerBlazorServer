using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

public class WaveformPeaksServiceTests
{
    private static AudioJobScheduler CreateScheduler(AudioLimitsOptions? limits = null) =>
        new(limits ?? new AudioLimitsOptions(), NullLogger<AudioJobScheduler>.Instance);

    [Fact]
    public async Task GetPeaksAsync_CachesHitAndInvalidatesOnMtimeOrSizeChange()
    {
        using var dir = new TestDirectory();
        var filePath = dir.GetFilePath("track.wav");
        await File.WriteAllBytesAsync(filePath, [1, 2, 3, 4], TestContext.Current.CancellationToken);

        var scheduler = CreateScheduler();
        var calls = 0;
        using var service = new WaveformPeaksService(
            scheduler,
            new AudioLimitsOptions(),
            (_, buckets, _, _) =>
            {
                var callNum = Interlocked.Increment(ref calls);
                return Task.FromResult(Enumerable.Repeat((byte)callNum, buckets).ToArray());
            });

        var ct = TestContext.Current.CancellationToken;
        var first = await service.GetPeaksAsync(filePath, "ws-a", 16, ct);
        var second = await service.GetPeaksAsync(filePath, "ws-a", 16, ct);
        Assert.Equal(1, calls);
        Assert.Equal(first, second);

        // Case-different path resolves to the same MemoryCache entry on case-insensitive filesystems.
        var altCasePath = Path.Combine(dir.RootPath, "TRACK.WAV");
        if (File.Exists(altCasePath))
        {
            var third = await service.GetPeaksAsync(altCasePath, "ws-a", 16, ct);
            Assert.Equal(1, calls);
            Assert.Equal(first, third);
        }

        // Changing LastWriteTimeUtc invalidates cache.
        File.SetLastWriteTimeUtc(filePath, File.GetLastWriteTimeUtc(filePath).AddSeconds(5));
        var afterMtime = await service.GetPeaksAsync(filePath, "ws-a", 16, ct);
        Assert.Equal(2, calls);
        Assert.Equal((byte)2, afterMtime[0]);

        // Changing file size invalidates cache (even with same mtime).
        var savedTime = File.GetLastWriteTimeUtc(filePath);
        await File.WriteAllBytesAsync(filePath, [1, 2, 3, 4, 5, 6], ct);
        File.SetLastWriteTimeUtc(filePath, savedTime);
        var afterSize = await service.GetPeaksAsync(filePath, "ws-a", 16, ct);
        Assert.Equal(3, calls);
        Assert.Equal((byte)3, afterSize[0]);
    }

    [Fact]
    public async Task GetPeaksAsync_CoalescesConcurrentRequestsIntoSingleExtraction()
    {
        using var dir = new TestDirectory();
        var filePath = dir.GetFilePath("concurrent.wav");
        await File.WriteAllBytesAsync(filePath, [1, 2, 3], TestContext.Current.CancellationToken);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var scheduler = CreateScheduler();
        using var service = new WaveformPeaksService(
            scheduler,
            new AudioLimitsOptions(),
            async (_, buckets, _, _) =>
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult();
                await release.Task;
                return Enumerable.Repeat((byte)77, buckets).ToArray();
            });

        var ct = TestContext.Current.CancellationToken;
        var task1 = service.GetPeaksAsync(filePath, "ws-a", 8, ct);
        await started.Task.WaitAsync(ct);
        var task2 = service.GetPeaksAsync(filePath, "ws-a", 8, ct);

        release.SetResult();
        var results = await Task.WhenAll(task1, task2);

        Assert.Equal(1, calls);
        Assert.Equal(results[0], results[1]);
        Assert.All(results[0], b => Assert.Equal((byte)77, b));
    }

    [Fact]
    public async Task GetPeaksAsync_TracksWaiterCancellation_AndDoesNotCacheWhenAllCancel()
    {
        using var dir = new TestDirectory();
        var filePath = dir.GetFilePath("cancel.wav");
        await File.WriteAllBytesAsync(filePath, [1, 2, 3], TestContext.Current.CancellationToken);

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var scheduler = CreateScheduler();
        using var service = new WaveformPeaksService(
            scheduler,
            new AudioLimitsOptions(),
            async (_, buckets, _, innerCt) =>
            {
                var callNum = Interlocked.Increment(ref calls);
                if (callNum == 1)
                {
                    firstStarted.TrySetResult();
                    await firstRelease.Task.WaitAsync(innerCt);
                    return Enumerable.Repeat((byte)11, buckets).ToArray();
                }

                if (callNum == 2)
                {
                    // Await the registration itself. A separate cancellable delay can unwind
                    // this scope and dispose the registration before its callback runs.
                    using var reg = innerCt.Register(() => secondCancelled.TrySetResult());
                    secondStarted.SetResult();
                    await secondCancelled.Task;
                    innerCt.ThrowIfCancellationRequested();
                }

                return new byte[buckets];
            });

        var ct = TestContext.Current.CancellationToken;
        using var ctsA = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var callerA = service.GetPeaksAsync(filePath, "ws-a", 8, ctsA.Token);
        await firstStarted.Task.WaitAsync(ct);
        var callerB = service.GetPeaksAsync(filePath, "ws-a", 8, ct);

        // Cancelling only Caller A lets Caller B succeed and populate the cache.
        await ctsA.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callerA);
        firstRelease.SetResult();
        var resultB = await callerB;
        Assert.All(resultB, b => Assert.Equal((byte)11, b));
        Assert.Equal(1, calls);

        // Cancelling ALL waiters on a fresh bucket count cancels the underlying extractor token and skips caching.
        using var ctsOnly = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var onlyCaller = service.GetPeaksAsync(filePath, "ws-a", 12, ctsOnly.Token);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await ctsOnly.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => onlyCaller);
        await secondCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(2, calls);

        var retry = await service.GetPeaksAsync(filePath, "ws-a", 12, ct);
        Assert.Equal(12, retry.Length);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task GetPeaksAsync_RunsOnPeaksLane_NotProcessing()
    {
        using var dir = new TestDirectory();
        var filePath = dir.GetFilePath("lane.wav");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllBytesAsync(filePath, [1, 2, 3], ct);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var limits = new AudioLimitsOptions
        {
            MaxConcurrentPeakJobs = 1,
            MaxQueuedPeakJobs = 0,
            MaxConcurrentProcessingJobs = 1,
            MaxQueuedJobs = 0
        };
        var scheduler = CreateScheduler(limits);
        using var service = new WaveformPeaksService(
            scheduler,
            limits,
            async (_, buckets, _, innerCt) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(innerCt);
                return new byte[buckets];
            });

        var pending = service.GetPeaksAsync(filePath, "ws-a", 8, ct);
        await started.Task.WaitAsync(ct);

        await Assert.ThrowsAsync<UserFacingException>(() =>
            scheduler.RunUnscopedAsync(AudioJobKind.Peaks, _ => Task.FromResult(true), ct));
        Assert.True(await scheduler.RunAsync(
            SoundChanger.Core.Tenancy.WorkspaceKey.CreateGuest(),
            AudioJobKind.Processing,
            _ => Task.FromResult(true),
            cancellationToken: ct));

        release.SetResult();
        await pending;
        Assert.True(await scheduler.RunUnscopedAsync(AudioJobKind.Peaks, _ => Task.FromResult(true), ct));
    }

    [Fact]
    public async Task GetPeaksAsync_FiveFilesSameWorkspace_AtMostTwoExtractions()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var files = new string[5];
        for (var i = 0; i < files.Length; i++)
        {
            files[i] = dir.GetFilePath($"track-{i}.wav");
            await File.WriteAllBytesAsync(files[i], [(byte)(i + 1)], ct);
        }

        var active = 0;
        var peak = 0;
        var twoRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var scheduler = CreateScheduler(new AudioLimitsOptions
        {
            MaxConcurrentPeakJobs = 8,
            MaxQueuedPeakJobs = 16
        });
        using var service = new WaveformPeaksService(
            scheduler,
            new AudioLimitsOptions(),
            async (_, buckets, _, innerCt) =>
            {
                var now = Interlocked.Increment(ref active);
                while (true)
                {
                    var currentPeak = Volatile.Read(ref peak);
                    if (now <= currentPeak || Interlocked.CompareExchange(ref peak, now, currentPeak) == currentPeak)
                    {
                        break;
                    }
                }

                if (now == WaveformPeaksService.MaxPeakJobsPerWorkspace)
                {
                    twoRunning.TrySetResult();
                }

                await release.Task.WaitAsync(innerCt);
                await Task.Yield();
                Interlocked.Decrement(ref active);
                return new byte[buckets];
            });

        var tasks = files.Select(f => service.GetPeaksAsync(f, "ws-a", 8, ct)).ToArray();

        await twoRunning.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await Task.Delay(30, ct);
        Assert.Equal(WaveformPeaksService.MaxPeakJobsPerWorkspace, Volatile.Read(ref peak));

        release.SetResult();
        await Task.WhenAll(tasks);
        Assert.Equal(WaveformPeaksService.MaxPeakJobsPerWorkspace, Volatile.Read(ref peak));
    }

    [Fact]
    public async Task GetPeaksAsync_DifferentWorkspaces_NotLimitedByWorkspaceGate()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var files = Enumerable.Range(0, 3).Select(i => dir.GetFilePath($"ws-{i}.wav")).ToArray();
        foreach (var file in files)
        {
            await File.WriteAllBytesAsync(file, [1, 2, 3], ct);
        }

        var active = 0;
        var allRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var scheduler = CreateScheduler(new AudioLimitsOptions
        {
            MaxConcurrentPeakJobs = 4,
            MaxQueuedPeakJobs = 4
        });
        using var service = new WaveformPeaksService(
            scheduler,
            new AudioLimitsOptions(),
            async (_, buckets, _, innerCt) =>
            {
                if (Interlocked.Increment(ref active) == 3)
                {
                    allRunning.TrySetResult();
                }

                await release.Task.WaitAsync(innerCt);
                return new byte[buckets];
            });

        var t1 = service.GetPeaksAsync(files[0], "ws-a", 8, ct);
        var t2 = service.GetPeaksAsync(files[1], "ws-a", 8, ct);
        var t3 = service.GetPeaksAsync(files[2], "ws-b", 8, ct);

        await allRunning.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        release.SetResult();
        await Task.WhenAll(t1, t2, t3);
    }

    [Fact]
    public async Task GetPeaksAsync_CacheHit_DoesNotTouchLane()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var cachedPath = dir.GetFilePath("cached.wav");
        await File.WriteAllBytesAsync(cachedPath, [1, 2, 3], ct);

        var limits = new AudioLimitsOptions { MaxConcurrentPeakJobs = 1, MaxQueuedPeakJobs = 0 };
        var scheduler = CreateScheduler(limits);
        using var service = new WaveformPeaksService(
            scheduler,
            limits,
            (_, buckets, _, _) => Task.FromResult(Enumerable.Repeat((byte)99, buckets).ToArray()));

        var first = await service.GetPeaksAsync(cachedPath, "ws-a", 8, ct);

        // Saturate the entire Peaks lane; cache hit must still return without touching the lane.
        var laneStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLane = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.RunUnscopedAsync(
            AudioJobKind.Peaks,
            _ =>
            {
                laneStarted.TrySetResult();
                return releaseLane.Task;
            },
            ct);
        await laneStarted.Task.WaitAsync(ct);

        var second = await service.GetPeaksAsync(cachedPath, "ws-a", 8, ct);
        Assert.Equal(first, second);

        releaseLane.SetResult(true);
        await blocker;
    }

    [Fact]
    public async Task GetPeaksAsync_PeaksLaneFull_ThrowsServerBusy()
    {
        using var dir = new TestDirectory();
        var ct = TestContext.Current.CancellationToken;
        var fileA = dir.GetFilePath("a.wav");
        var fileB = dir.GetFilePath("b.wav");
        await File.WriteAllBytesAsync(fileA, [1, 2, 3], ct);
        await File.WriteAllBytesAsync(fileB, [4, 5, 6], ct);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limits = new AudioLimitsOptions { MaxConcurrentPeakJobs = 1, MaxQueuedPeakJobs = 0 };
        var scheduler = CreateScheduler(limits);
        using var service = new WaveformPeaksService(
            scheduler,
            limits,
            async (_, buckets, _, innerCt) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(innerCt);
                return new byte[buckets];
            });

        var first = service.GetPeaksAsync(fileA, "ws-a", 8, ct);
        await started.Task.WaitAsync(ct);

        var ex = await Assert.ThrowsAsync<UserFacingException>(() => service.GetPeaksAsync(fileB, "ws-b", 8, ct));
        Assert.Equal(503, ex.StatusCode);

        release.SetResult();
        await first;
    }

    [Fact]
    public async Task GetPeaksAsync_AutoBucketCount_CachesSeparatelyFromExplicit()
    {
        using var dir = new TestDirectory();
        var filePath = AudioTestFiles.WriteWave(dir.RootPath, "auto.wav", seconds: 30, sampleRate: 8000);
        var ct = TestContext.Current.CancellationToken;
        var scheduler = CreateScheduler();
        using var service = new WaveformPeaksService(scheduler, new AudioLimitsOptions());

        var firstAuto = await service.GetPeaksAsync(filePath, "ws-a", ct);
        var explicitPeaks = await service.GetPeaksAsync(filePath, "ws-a", 3200, ct);
        Assert.Equal(6000, firstAuto.Length);
        Assert.Equal(3200, explicitPeaks.Length);
        Assert.Same(firstAuto, await service.GetPeaksAsync(filePath, "ws-a", ct));
        Assert.Same(explicitPeaks, await service.GetPeaksAsync(filePath, "ws-a", 3200, ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ExplicitBucketCount_MustBePositive(int bucketCount)
    {
        using var dir = new TestDirectory();
        var path = AudioTestFiles.WriteWave(dir.RootPath);
        var ct = TestContext.Current.CancellationToken;
        var scheduler = CreateScheduler();
        using var service = new WaveformPeaksService(scheduler, new AudioLimitsOptions());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("bucketCount",
            () => service.GetPeaksAsync(path, "ws-a", bucketCount, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("bucketCount",
            () => WaveformPeaksExtractor.ExtractFromFileAsync(path, bucketCount, cancellationToken: ct));
    }

    [Fact]
    public async Task Dispose_DuringExtraction_AllowsPendingResultAndRejectsNewRequests()
    {
        using var dir = new TestDirectory();
        var path = AudioTestFiles.WriteWave(dir.RootPath);
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = CreateScheduler();
        using var service = new WaveformPeaksService(scheduler, new AudioLimitsOptions(),
            (_, _, _, innerCt) =>
            {
                started.SetResult();
                return release.Task.WaitAsync(innerCt);
            });

        var pending = service.GetPeaksAsync(path, "ws-a", ct);
        await started.Task.WaitAsync(ct);
        service.Dispose();
        byte[] peaks = [1, 2, 3];
        release.SetResult(peaks);

        Assert.Same(peaks, await pending);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.GetPeaksAsync(path, "ws-a", ct));
    }

    [Fact]
    public async Task GetPeaksAsync_EntryLargerThanCacheLimit_IsNotCached()
    {
        using var dir = new TestDirectory();
        var filePath = dir.GetFilePath("oversized.wav");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllBytesAsync(filePath, [1, 2, 3, 4], ct);

        var calls = 0;
        var scheduler = CreateScheduler();
        using var service = new WaveformPeaksService(
            scheduler,
            new AudioLimitsOptions(),
            (_, _, _, _) =>
            {
                var callNum = Interlocked.Increment(ref calls);
                return Task.FromResult(Enumerable.Repeat((byte)callNum, 4096).ToArray());
            },
            cacheSizeLimitKiB: 1);

        var first = await service.GetPeaksAsync(filePath, "ws-a", cancellationToken: ct);
        var second = await service.GetPeaksAsync(filePath, "ws-a", cancellationToken: ct);

        Assert.Equal(2, calls);
        Assert.Equal((byte)1, first[0]);
        Assert.Equal((byte)2, second[0]);
    }
}

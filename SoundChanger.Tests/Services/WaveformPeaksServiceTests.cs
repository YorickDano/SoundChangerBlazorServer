using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Services;

[TestCategory(TestCategory.Unit)]
public class WaveformPeaksServiceTests
{
    [Fact]
    public async Task GetPeaksAsync_CachesHitAndInvalidatesOnMtimeOrSizeChange()
    {
        using var dir = new TestDirectory();
        var filePath = dir.GetFilePath("track.wav");
        await File.WriteAllBytesAsync(filePath, [1, 2, 3, 4], TestContext.Current.CancellationToken);

        using var scheduler = new AudioJobScheduler();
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
        var first = await service.GetPeaksAsync(filePath, 16, ct);
        var second = await service.GetPeaksAsync(filePath, 16, ct);
        Assert.Equal(1, calls);
        Assert.Equal(first, second);

        // Case-different path resolves to the same MemoryCache entry on case-insensitive filesystems.
        var altCasePath = Path.Combine(dir.RootPath, "TRACK.WAV");
        if (File.Exists(altCasePath))
        {
            var third = await service.GetPeaksAsync(altCasePath, 16, ct);
            Assert.Equal(1, calls);
            Assert.Equal(first, third);
        }

        // Changing LastWriteTimeUtc invalidates cache.
        File.SetLastWriteTimeUtc(filePath, File.GetLastWriteTimeUtc(filePath).AddSeconds(5));
        var afterMtime = await service.GetPeaksAsync(filePath, 16, ct);
        Assert.Equal(2, calls);
        Assert.Equal((byte)2, afterMtime[0]);

        // Changing file size invalidates cache (even with same mtime).
        var savedTime = File.GetLastWriteTimeUtc(filePath);
        await File.WriteAllBytesAsync(filePath, [1, 2, 3, 4, 5, 6], ct);
        File.SetLastWriteTimeUtc(filePath, savedTime);
        var afterSize = await service.GetPeaksAsync(filePath, 16, ct);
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

        using var scheduler = new AudioJobScheduler();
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
        var task1 = service.GetPeaksAsync(filePath, 8, ct);
        await started.Task.WaitAsync(ct);
        var task2 = service.GetPeaksAsync(filePath, 8, ct);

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
        var firstTokenCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        using var scheduler = new AudioJobScheduler();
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

                using var reg = innerCt.Register(() => firstTokenCancelled.TrySetResult());
                await Task.Delay(Timeout.Infinite, innerCt);
                return new byte[buckets];
            });

        var ct = TestContext.Current.CancellationToken;
        using var ctsA = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var callerA = service.GetPeaksAsync(filePath, 8, ctsA.Token);
        await firstStarted.Task.WaitAsync(ct);
        var callerB = service.GetPeaksAsync(filePath, 8, ct);

        // Cancelling only Caller A lets Caller B succeed and populate the cache.
        await ctsA.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callerA);
        firstRelease.SetResult();
        var resultB = await callerB;
        Assert.All(resultB, b => Assert.Equal((byte)11, b));
        Assert.Equal(1, calls);

        // Cancelling ALL waiters on a fresh bucket count cancels the underlying extractor token and skips caching.
        using var ctsOnly = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var onlyCaller = service.GetPeaksAsync(filePath, 12, ctsOnly.Token);
        await ctsOnly.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => onlyCaller);
        await firstTokenCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ScheduleWarmup_PopulatesCacheAndIgnoresMissingFiles()
    {
        using var dir = new TestDirectory();
        var existingPath = dir.GetFilePath("warm.wav");
        var missingPath = dir.GetFilePath("missing.wav");
        await File.WriteAllBytesAsync(existingPath, [1, 2, 3], TestContext.Current.CancellationToken);

        var warmupDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        using var scheduler = new AudioJobScheduler();
        using var service = new WaveformPeaksService(
            scheduler,
            new AudioLimitsOptions(),
            (_, buckets, _, _) =>
            {
                Interlocked.Increment(ref calls);
                warmupDone.TrySetResult();
                return Task.FromResult(Enumerable.Repeat((byte)42, buckets).ToArray());
            },
            cacheSizeLimit: 2);

        // Missing file warm-up must be a silent no-op.
        service.ScheduleWarmup(missingPath);
        service.ScheduleWarmup(null);
        service.ScheduleWarmup("   ");

        // Existing file warm-up populates the cache.
        service.ScheduleWarmup(existingPath);
        var ct = TestContext.Current.CancellationToken;
        await warmupDone.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var cached = await service.GetPeaksAsync(existingPath, cancellationToken: ct);
        Assert.Equal(1, calls);
        Assert.Equal((byte)42, cached[0]);
    }
}

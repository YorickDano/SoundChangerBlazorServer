using Microsoft.Extensions.Caching.Memory;
using SoundChanger.Infrastructure.Caching;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class SingleFlightCacheTests
{
    private static MemoryCacheEntryOptions CacheResult(string _) => new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentCallers_ShareOneFactoryInvocation(bool cancelWhenAbandoned)
    {
        using var cache = new SingleFlightCache<string>(2);
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        Task<string> Factory(CancellationToken token)
        {
            Assert.Equal(cancelWhenAbandoned, token.CanBeCanceled);
            Interlocked.Increment(ref calls);
            return gate.Task;
        }

        var callers = Enumerable.Range(0, 10)
            .Select(_ => cache.GetOrCreateAsync("k", Factory, CacheResult, cancelWhenAbandoned, ct))
            .ToArray();

        gate.SetResult("shared");
        Assert.All(await Task.WhenAll(callers), value => Assert.Equal("shared", value));
        Assert.Equal(1, calls);
        Assert.Equal(0, cache.InFlightCount);
    }

    [Fact]
    public async Task OneOfTwoWaitersCancels_OtherGetsResult()
    {
        using var cache = new SingleFlightCache<string>(2);
        using var caller = new CancellationTokenSource();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> Load(CancellationToken ct) => cache.GetOrCreateAsync(
            "k", token => gate.Task.WaitAsync(token), CacheResult, cancelWhenAbandoned: true, ct);

        var first = Load(caller.Token);
        var second = Load(TestContext.Current.CancellationToken);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        gate.SetResult("shared");
        Assert.Equal("shared", await second);
        Assert.Equal(0, cache.InFlightCount);
    }

    [Fact]
    public async Task LastWaiterCancels_LateResultCannotOverwriteReplacement()
    {
        using var cache = new SingleFlightCache<string>(2);
        using var caller = new CancellationTokenSource();
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource<string>();
        CancellationToken underlying = default;
        var abandoned = cache.GetOrCreateAsync("k", token =>
        {
            underlying = token;
            return gate.Task;
        }, CacheResult, cancelWhenAbandoned: true, caller.Token);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.True(underlying.IsCancellationRequested);
        Assert.Equal(0, cache.InFlightCount);

        Task<string> Load(string value) => cache.GetOrCreateAsync(
            "k", _ => Task.FromResult(value), CacheResult, cancelWhenAbandoned: true, ct);
        Assert.Equal("fresh", await Load("fresh"));
        gate.SetResult("stale");
        Assert.Equal("fresh", await Load("retry"));
    }

    [Fact]
    public async Task LastWaiterCancels_EmptyCache_NothingCached()
    {
        using var cache = new SingleFlightCache<string>(2);
        using var caller = new CancellationTokenSource();
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource<string>();
        CancellationToken underlying = default;

        var abandoned = cache.GetOrCreateAsync("k", token =>
        {
            underlying = token;
            return gate.Task;
        }, CacheResult, cancelWhenAbandoned: true, caller.Token);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.True(underlying.IsCancellationRequested);

        gate.SetResult("stale");
        Assert.Equal(0, cache.InFlightCount);
        Assert.Equal("fresh", await cache.GetOrCreateAsync("k", _ => Task.FromResult("fresh"), CacheResult, true, ct));
    }

    [Fact]
    public async Task GetOrCreateAsync_AfterDispose_SwallowsObjectDisposedAndReturnsFactoryResult()
    {
        var cache = new SingleFlightCache<string>(2);
        cache.Dispose();
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;

        Task<string> Load(string value) => cache.GetOrCreateAsync("k", _ =>
        {
            calls++;
            return Task.FromResult(value);
        }, CacheResult, cancelWhenAbandoned: true, ct);

        Assert.Equal("first", await Load("first"));
        Assert.Equal("second", await Load("second"));
        Assert.Equal(2, calls);
        Assert.Equal(0, cache.InFlightCount);
    }

    [Fact]
    public async Task GetOrCreateAsync_DisposedDuringLoad_ReturnsFactoryResultWithoutThrowing()
    {
        var cache = new SingleFlightCache<string>(2);
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var load = cache.GetOrCreateAsync("k", _ => gate.Task, CacheResult, cancelWhenAbandoned: true, ct);
        cache.Dispose();
        gate.SetResult("loaded");

        Assert.Equal("loaded", await load);
        Assert.Equal(0, cache.InFlightCount);
    }

    [Fact]
    public async Task CancellationWhileChoosingEntryOptions_PreventsLatePublication()
    {
        using var cache = new SingleFlightCache<string>(2);
        using var caller = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        var ct = TestContext.Current.CancellationToken;
        var selecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<string>();
        var abandoned = cache.GetOrCreateAsync("k", _ => gate.Task, _ =>
        {
            selecting.SetResult();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(5), ct));
            return new MemoryCacheEntryOptions();
        }, cancelWhenAbandoned: true, caller.Token);

        // Run the synchronous continuation on a worker so we can pause just before publication.
        var completing = Task.Run(() => gate.SetResult("stale"), ct);
        await selecting.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        try
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
            await cache.GetOrCreateAsync("k", _ => Task.FromResult("fresh"), CacheResult, true, ct);
        }
        finally
        {
            resume.Set();
            await completing;
        }

        var cached = await cache.GetOrCreateAsync("k", _ => Task.FromResult("retry"), CacheResult, true, ct);
        Assert.Equal("fresh", cached);
    }

    [Fact]
    public async Task AbandonedNonCancellableLoad_RemainsJoinableAndCachesResult()
    {
        using var cache = new SingleFlightCache<string>(2);
        using var caller = new CancellationTokenSource();
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        Task<string> Load(CancellationToken token) => cache.GetOrCreateAsync("k", flightToken =>
        {
            Assert.False(flightToken.CanBeCanceled);
            calls++;
            return gate.Task;
        }, CacheResult, cancelWhenAbandoned: false, token);

        var abandoned = Load(caller.Token);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.Equal(1, cache.InFlightCount);

        var lateCaller = Load(ct);
        gate.SetResult("result");
        Assert.Equal("result", await lateCaller);
        Assert.Equal(0, cache.InFlightCount);
        Assert.Equal("result", await Load(ct));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnwatchedLoad_CompletesAndRetainsOnlySuccess(bool fail)
    {
        using var cache = new SingleFlightCache<string>(2);
        using var caller = new CancellationTokenSource();
        var gate = new TaskCompletionSource<string>();
        var abandoned = cache.GetOrCreateAsync("k", _ => gate.Task, CacheResult, false, caller.Token);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        if (fail)
        {
            gate.SetException(new InvalidOperationException());
        }
        else
        {
            gate.SetResult("cached");
        }

        Assert.Equal(0, cache.InFlightCount);
        var result = await cache.GetOrCreateAsync(
            "k", _ => Task.FromResult("retried"), CacheResult, false, TestContext.Current.CancellationToken);
        Assert.Equal(fail ? "retried" : "cached", result);
    }

    [Fact]
    public async Task FactoryThrows_AllWaitersObserveFailure_NextCallRetries()
    {
        using var cache = new SingleFlightCache<string>(2);
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = cache.GetOrCreateAsync("k", _ => gate.Task, CacheResult, true, ct);
        var second = cache.GetOrCreateAsync("k", _ => gate.Task, CacheResult, true, ct);
        var error = new InvalidOperationException();
        gate.SetException(error);

        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => first));
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => second));
        Assert.Equal(0, cache.InFlightCount);
        Assert.Equal("ok", await cache.GetOrCreateAsync("k", _ => Task.FromResult("ok"), CacheResult, true, ct));
    }

    [Fact]
    public async Task FactoryThrowsSynchronously_DoesNotLeakInFlightEntry()
    {
        using var cache = new SingleFlightCache<string>(2);
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetOrCreateAsync<string>("k", _ => throw new InvalidOperationException(), CacheResult, true, ct));
        Assert.Equal(0, cache.InFlightCount);
    }

    [Fact]
    public async Task NullEntryOptions_NextCallStartsNewFlight()
    {
        using var cache = new SingleFlightCache<string>(2);
        var ct = TestContext.Current.CancellationToken;
        Task<string> Load(string value) => cache.GetOrCreateAsync("k", _ => Task.FromResult(value), _ => null, true, ct);

        Assert.Equal("one", await Load("one"));
        Assert.Equal("two", await Load("two"));
        Assert.Equal(0, cache.InFlightCount);
    }

    [Fact]
    public async Task RespectsSizeLimit()
    {
        using var cache = new SingleFlightCache<string>(2);
        var ct = TestContext.Current.CancellationToken;
        Task<string> Load(string key, string value) =>
            cache.GetOrCreateAsync(key, _ => Task.FromResult(value), CacheResult, true, ct);

        await Load("k1", "v1");
        await Load("k2", "v2");
        await Load("k3", "v3");
        Assert.Equal("v1", await Load("k1", "reload"));
        Assert.Equal("reload", await Load("k3", "reload"));
    }

    [Fact(Timeout = 30_000)]
    public async Task LastWaiterLeavesAtCompletion_NoDeadlockOrLeak()
    {
        using var cache = new SingleFlightCache<int>(2);
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 1_000; i++)
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var load = cache.GetOrCreateAsync(i, _ => gate.Task, _ => null, true, caller.Token);
            var cancel = Task.Run(caller.Cancel, ct);
            if (i % 2 == 0)
            {
                await Task.Yield();
            }

            gate.SetResult("done");
            await cancel;
            try
            {
                Assert.Equal("done", await load);
            }
            catch (OperationCanceledException) when (caller.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Both completion and last-waiter cancellation can win.
            }

            Assert.Equal(0, cache.InFlightCount);
        }
    }
}

using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class YoutubeSearchCacheTests
{
    [Theory]
    [InlineData("  LoFi   Beats\t\nMix  ", "lofi beats mix")]
    [InlineData("Synthwave", "synthwave")]
    [InlineData("   ", "")]
    public void NormalizeSearchQuery_TrimsCollapsesWhitespaceAndLowercases(string input, string expected)
    {
        Assert.Equal(expected, YoutubeSearchCache.NormalizeSearchQuery(input));
    }

    [Fact]
    public void ResolvePlaylistCacheKey_UsesCaseSensitiveExtractedIdForDifferentUrlFormats()
    {
        const string playlistId = "PLaBcDeFgHiJkLmNoPqRsTuVwXyZ1234";

        var (fromFullUrl, id1) = YoutubeSearchCache.ResolvePlaylistCacheKey(
            $"https://www.youtube.com/playlist?list={playlistId}");
        var (fromWatchUrl, id2) = YoutubeSearchCache.ResolvePlaylistCacheKey(
            $"https://www.youtube.com/watch?v=dQw4w9WgXcQ&list={playlistId}");
        var (fromListFragment, id3) = YoutubeSearchCache.ResolvePlaylistCacheKey($"list={playlistId}");
        var (differentCase, id4) = YoutubeSearchCache.ResolvePlaylistCacheKey($"list={playlistId.ToLowerInvariant()}");

        Assert.Equal(playlistId, id1);
        Assert.Equal(playlistId, id2);
        Assert.Equal(playlistId, id3);
        Assert.Equal(fromFullUrl, fromWatchUrl);
        Assert.Equal(fromFullUrl, fromListFragment);
        Assert.NotEqual(fromFullUrl, differentCase);
        Assert.Equal(playlistId.ToLowerInvariant(), id4);
    }

    [Fact]
    public void ResolvePlaylistCacheKey_NormalizesFreeTextPlaylistQueries()
    {
        var (k1, id1) = YoutubeSearchCache.ResolvePlaylistCacheKey("  Chill   Synthwave ");
        var (k2, id2) = YoutubeSearchCache.ResolvePlaylistCacheKey("chill synthwave");

        Assert.Null(id1);
        Assert.Null(id2);
        Assert.Equal(k1, k2);
    }

    [Fact]
    public async Task GetOrCreateAsync_CoalescesConcurrentRequestsForSameKey()
    {
        using var cache = new YoutubeSearchCache();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => cache.GetOrCreateAsync("yt:search:video:lofi", () =>
            {
                Interlocked.Increment(ref invocations);
                return gate.Task;
            }))
            .ToArray();

        gate.SetResult("shared-result");
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, invocations);
        Assert.All(results, r => Assert.Equal("shared-result", r));
    }

    [Fact]
    public async Task GetOrCreateAsync_DoesNotCacheFailures()
    {
        using var cache = new YoutubeSearchCache();
        var attempts = 0;

        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetOrCreateAsync<string>("yt:search:video:flaky", () =>
            {
                attempts++;
                return Task.FromException<string>(new InvalidOperationException("transient"));
            }, ct));

        var value = await cache.GetOrCreateAsync("yt:search:video:flaky", () =>
        {
            attempts++;
            return Task.FromResult("recovered");
        }, ct);

        Assert.Equal("recovered", value);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task GetOrCreateAsync_RespectsBoundedSizeLimit()
    {
        using var cache = new YoutubeSearchCache(sizeLimit: 2);
        var ct = TestContext.Current.CancellationToken;

        await cache.GetOrCreateAsync("k1", () => Task.FromResult("v1"), ct);
        await cache.GetOrCreateAsync("k2", () => Task.FromResult("v2"), ct);
        await cache.GetOrCreateAsync("k3", () => Task.FromResult("v3"), ct);

        // Existing entries remain cached while the over-limit entry was not retained past SizeLimit.
        Assert.Equal("v1", await cache.GetOrCreateAsync("k1", () => Task.FromResult("v1-reload"), ct));
        Assert.Equal("v3-reload", await cache.GetOrCreateAsync("k3", () => Task.FromResult("v3-reload"), ct));
    }

    [Fact]
    public async Task GetOrCreateAsync_CancelledWaiterDoesNotLeaveStaleFaultedInFlightEntry()
    {
        using var cache = new YoutubeSearchCache();
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource<string>();
        using var callerCts = new CancellationTokenSource();

        var abandoned = cache.GetOrCreateAsync("yt:search:video:cancel", () => gate.Task, callerCts.Token);
        await callerCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        // Underlying load faults after the lone waiter has already left; synchronous
        // continuation ensures LoadAndCacheAsync's finally cleanup completes before retry.
        gate.SetException(new InvalidOperationException("upstream error"));

        // A subsequent caller retries cleanly instead of observing the stale faulted task.
        var recovered = await cache.GetOrCreateAsync("yt:search:video:cancel", () => Task.FromResult("ok"), ct);
        Assert.Equal("ok", recovered);
    }

    [Fact]
    public async Task GetOrCreateAsync_SkipsCachingWhenShouldCacheReturnsFalse()
    {
        using var cache = new YoutubeSearchCache();
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;

        var first = await cache.GetOrCreateAsync(
            "yt:search:playlist:id:PLempty",
            () =>
            {
                calls++;
                return Task.FromResult(Array.Empty<string>());
            },
            ct,
            shouldCache: static items => items.Length > 0);

        var second = await cache.GetOrCreateAsync(
            "yt:search:playlist:id:PLempty",
            () =>
            {
                calls++;
                return Task.FromResult(new[] { "track-1" });
            },
            ct,
            shouldCache: static items => items.Length > 0);

        var third = await cache.GetOrCreateAsync(
            "yt:search:playlist:id:PLempty",
            () =>
            {
                calls++;
                return Task.FromResult(new[] { "track-2" });
            },
            ct,
            shouldCache: static items => items.Length > 0);

        Assert.Empty(first);
        Assert.Equal(["track-1"], second);
        Assert.Equal(["track-1"], third);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void BuildMusicSearchCacheKey_NormalizesQueryAndPreservesCaseSensitivePageToken()
    {
        var k1 = YoutubeSearchCache.BuildMusicSearchCacheKey("  LoFi  Mix ", 25, "AbC123");
        var k2 = YoutubeSearchCache.BuildMusicSearchCacheKey("lofi mix", 25, "AbC123");
        var k3 = YoutubeSearchCache.BuildMusicSearchCacheKey("lofi mix", 25, "abc123");
        var k4 = YoutubeSearchCache.BuildMusicSearchCacheKey("lofi mix", 25, null);

        Assert.Equal(k1, k2);
        Assert.NotEqual(k1, k3);
        Assert.NotEqual(k1, k4);
    }

    [Fact]
    public async Task GetOrCreateAsync_CachesEmptyResultsUsingGetCacheDuration()
    {
        using var cache = new YoutubeSearchCache(
            duration: TimeSpan.FromMinutes(30),
            emptyDuration: TimeSpan.FromMinutes(5));
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;

        var first = await cache.GetOrCreateAsync(
            "yt:search:video:empty",
            () =>
            {
                calls++;
                return Task.FromResult(Array.Empty<string>());
            },
            ct,
            getCacheDuration: items => items.Length > 0 ? cache.DefaultCacheDuration : cache.EmptyCacheDuration);

        var second = await cache.GetOrCreateAsync(
            "yt:search:video:empty",
            () =>
            {
                calls++;
                return Task.FromResult(new[] { "reloaded" });
            },
            ct,
            getCacheDuration: items => items.Length > 0 ? cache.DefaultCacheDuration : cache.EmptyCacheDuration);

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GetOrCreateCancellableAsync_CancelsUnderlyingWorkOnlyWhenZeroWaitersRemain()
    {
        using var cache = new YoutubeSearchCache();
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var underlyingCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var waiter1Cts = new CancellationTokenSource();
        using var waiter2Cts = new CancellationTokenSource();

        Task<string> Factory(CancellationToken flightCt)
        {
            started.TrySetResult();
            flightCt.Register(() => underlyingCancelled.TrySetResult());
            return Task.Delay(Timeout.InfiniteTimeSpan, flightCt).ContinueWith(_ => "done", TaskScheduler.Default);
        }

        var task1 = cache.GetOrCreateCancellableAsync("yt:search:playlist:id:PLcancel", Factory, waiter1Cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        var task2 = cache.GetOrCreateCancellableAsync("yt:search:playlist:id:PLcancel", Factory, waiter2Cts.Token);

        // Cancelling waiter 1 must NOT cancel the shared flight while waiter 2 is still waiting.
        await waiter1Cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task1);
        Assert.False(underlyingCancelled.Task.IsCompleted);

        // Cancelling the last remaining waiter cancels the underlying flight immediately.
        await waiter2Cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task2);
        await underlyingCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        // Subsequent caller starts a fresh flight cleanly.
        var recovered = await cache.GetOrCreateCancellableAsync(
            "yt:search:playlist:id:PLcancel",
            _ => Task.FromResult("fresh"),
            ct);
        Assert.Equal("fresh", recovered);
    }
}

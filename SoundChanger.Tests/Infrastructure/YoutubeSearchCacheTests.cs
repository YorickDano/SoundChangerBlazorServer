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

    [Theory]
    [InlineData(true, 5)]
    [InlineData(false, 30)]
    public async Task GetOrCreateAsync_AppliesDurationFromResult(bool empty, int minutes)
    {
        using var cache = new YoutubeSearchCache();
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;
        string[] result = empty ? [] : ["track"];

        Task<string[]> Load() => cache.GetOrCreateAsync(
            "yt:search:video:query",
            _ =>
            {
                calls++;
                return Task.FromResult(result);
            },
            items =>
            {
                var duration = items.Length > 0 ? cache.DefaultCacheDuration : cache.EmptyCacheDuration;
                Assert.Equal(TimeSpan.FromMinutes(minutes), duration);
                return duration;
            },
            cancelWhenAbandoned: false,
            ct);

        Assert.Same(result, await Load());
        Assert.Same(result, await Load());
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task GetOrCreateAsync_SkipsMissingOrNonPositiveDuration(int? seconds)
    {
        using var cache = new YoutubeSearchCache();
        var ct = TestContext.Current.CancellationToken;
        var ttl = seconds is int n ? TimeSpan.FromSeconds(n) : (TimeSpan?)null;
        var first = await cache.GetOrCreateAsync("k", _ => Task.FromResult("one"), _ => ttl, false, ct);
        var second = await cache.GetOrCreateAsync("k", _ => Task.FromResult("two"), _ => ttl, false, ct);

        Assert.Equal("one", first);
        Assert.Equal("two", second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetOrCreateAsync_LongKeysBypassBothCacheAndCoalescing(bool cancelWhenAbandoned)
    {
        using var cache = new YoutubeSearchCache();
        using var caller = new CancellationTokenSource();
        var key = new string('x', YoutubeSearchCache.MaxCacheableKeyLength + 1);
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        Task<string> Load() => cache.GetOrCreateAsync(
            key,
            token =>
            {
                Assert.Equal(cancelWhenAbandoned ? caller.Token : CancellationToken.None, token);
                return ++calls == 1 ? gate.Task : Task.FromResult("fresh");
            },
            _ => cache.DefaultCacheDuration,
            cancelWhenAbandoned,
            caller.Token);

        var first = Load();
        var second = Load();
        gate.SetResult("first");
        Assert.Equal("first", await first);
        Assert.Equal("fresh", await second);
        Assert.Equal("fresh", await Load());
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task GetOrCreateAsync_CancelWhenAbandoned_CancelsUnderlyingWorkOnlyWhenZeroWaitersRemain()
    {
        using var cache = new YoutubeSearchCache();
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var underlyingCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var waiter1Cts = new CancellationTokenSource();
        using var waiter2Cts = new CancellationTokenSource();

        async Task<string> Factory(CancellationToken flightCt)
        {
            started.TrySetResult();
            using var _ = flightCt.Register(() => underlyingCancelled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, flightCt);
            return "done";
        }

        var task1 = cache.GetOrCreateAsync(
            "yt:search:playlist:id:PLcancel", Factory, _ => cache.DefaultCacheDuration, cancelWhenAbandoned: true, waiter1Cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        var task2 = cache.GetOrCreateAsync(
            "yt:search:playlist:id:PLcancel", Factory, _ => cache.DefaultCacheDuration, cancelWhenAbandoned: true, waiter2Cts.Token);

        // Cancelling waiter 1 must NOT cancel the shared flight while waiter 2 is still waiting.
        await waiter1Cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task1);
        Assert.False(underlyingCancelled.Task.IsCompleted);

        // Cancelling the last remaining waiter cancels the underlying flight immediately.
        await waiter2Cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task2);
        await underlyingCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        // Subsequent caller starts a fresh flight cleanly.
        var recovered = await cache.GetOrCreateAsync(
            "yt:search:playlist:id:PLcancel",
            _ => Task.FromResult("fresh"),
            _ => cache.DefaultCacheDuration,
            cancelWhenAbandoned: true,
            ct);
        Assert.Equal("fresh", recovered);
    }
}

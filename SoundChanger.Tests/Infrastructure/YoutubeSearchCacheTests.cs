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
    public void BuildPlaylistKeys_PreserveCaseSensitiveIdAndNormalizeQueries()
    {
        const string playlistId = "PLaBcDeFgHiJkLmNoPqRsTuVwXyZ1234";

        var upper = YoutubeSearchCache.BuildPlaylistByIdCacheKey(playlistId);
        var lower = YoutubeSearchCache.BuildPlaylistByIdCacheKey(playlistId.ToLowerInvariant());
        Assert.NotEqual(upper, lower);

        var q1 = YoutubeSearchCache.BuildPlaylistQueryCacheKey("  Chill   Synthwave ");
        var q2 = YoutubeSearchCache.BuildPlaylistQueryCacheKey("chill synthwave");
        Assert.Equal(q1, q2);
        Assert.NotEqual(upper, q1);
    }

    [Fact]
    public void BuildSearchCacheKey_DistinguishesScopeAndCaseSensitivePageToken()
    {
        var k1 = YoutubeSearchCache.BuildSearchCacheKey(YoutubeSearchScope.Music, "AbC123", "  LoFi  Mix ");
        var k2 = YoutubeSearchCache.BuildSearchCacheKey(YoutubeSearchScope.Music, "AbC123", "lofi mix");
        var k3 = YoutubeSearchCache.BuildSearchCacheKey(YoutubeSearchScope.Music, "abc123", "lofi mix");
        var k4 = YoutubeSearchCache.BuildSearchCacheKey(YoutubeSearchScope.Music, null, "lofi mix");
        var k5 = YoutubeSearchCache.BuildSearchCacheKey(YoutubeSearchScope.Video, null, "lofi mix");

        Assert.Equal(k1, k2);
        Assert.NotEqual(k1, k3);
        Assert.NotEqual(k1, k4);
        Assert.NotEqual(k4, k5);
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
            "yt:public:search:video::query",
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
            "yt:public:playlist:id:RDcancel", Factory, _ => cache.DefaultCacheDuration, cancelWhenAbandoned: true, waiter1Cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        var task2 = cache.GetOrCreateAsync(
            "yt:public:playlist:id:RDcancel", Factory, _ => cache.DefaultCacheDuration, cancelWhenAbandoned: true, waiter2Cts.Token);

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
            "yt:public:playlist:id:RDcancel",
            _ => Task.FromResult("fresh"),
            _ => cache.DefaultCacheDuration,
            cancelWhenAbandoned: true,
            ct);
        Assert.Equal("fresh", recovered);
    }
}

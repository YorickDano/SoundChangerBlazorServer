using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;

namespace SoundChanger.Tests.ViewModels;

[TestCategory(TestCategory.Unit)]
public class YoutubeMusicViewModelTests
{
    private const string DefaultUserId = "google:user-1";

    [Fact]
    public async Task InitializeAsync_GuestState_RequiresSignInAndAllowsPublicSearch()
    {
        using var harness = new YoutubeMusicTestHarness().AsGuest();
        harness.YoutubeMusicService.OnSearch = (_, _) =>
            Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>(
                ([TestYoutubeData.Track("pub-1", "Public Song")], null));
        var vm = harness.ViewModel;

        await vm.InitializeAsync();

        Assert.True(vm.NeedsSignIn);
        Assert.False(vm.NeedsYoutubeConnection);
        Assert.True(vm.NeedsAuthorization);
        Assert.False(vm.IsConnected);
        Assert.Equal("Sign in with Google", vm.ConnectButtonLabel);

        vm.SearchQuery = "synthwave";
        await vm.SearchAsync();

        var result = Assert.Single(vm.SearchResults);
        Assert.Equal("pub-1", result.Id);
    }

    [Fact]
    public async Task InitializeAsync_UnconfiguredGoogleOAuth_DisablesSignInWithClearHint()
    {
        using var harness = new YoutubeMusicTestHarness()
            .AsGuest()
            .WithUnconfiguredGoogleOAuth();
        var vm = harness.ViewModel;

        await vm.InitializeAsync();

        Assert.False(vm.IsGoogleAuthConfigured);
        Assert.Contains("not configured", vm.HeaderMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InitializeAsync_SignedInWithoutYoutubeTokens_PromptsConnectYoutube()
    {
        using var harness = new YoutubeMusicTestHarness().AsAuthenticated(DefaultUserId);
        var vm = harness.ViewModel;

        await vm.InitializeAsync();

        Assert.False(vm.NeedsSignIn);
        Assert.True(vm.NeedsYoutubeConnection);
        Assert.True(vm.NeedsAuthorization);
        Assert.Equal("Connect YouTube Music", vm.ConnectButtonLabel);
    }

    [Fact]
    public async Task InitializeAsync_AppliesSafeAuthFeedbackFromQuery()
    {
        using var harness = new YoutubeMusicTestHarness().AsAuthenticated(DefaultUserId);
        var vm = harness.ViewModel;

        await vm.InitializeAsync(auth: "failed", reason: "state");
        Assert.Contains("expired or was invalid", vm.ExploreError);

        await vm.InitializeAsync(auth: "disconnected", reason: null);
        Assert.Contains("disconnected", vm.StatusMessage);
        Assert.Null(vm.ExploreError);
    }

    [Fact]
    public async Task LoadMoreLikedAsync_ClearsNextPageTokenWhenLastPageReached()
    {
        using var harness = new YoutubeMusicTestHarness().AsAuthenticated(DefaultUserId);
        harness.YoutubeMusicService.LikedPages["page-2"] = (
            [TestYoutubeData.Track("t2", "Track 2", duration: TimeSpan.FromMinutes(3))],
            null);
        harness.OAuthTokenStore.Seed(DefaultUserId, "token");
        harness.YoutubeTracksStore.Seed(
            DefaultUserId,
            TestYoutubeData.Cached(
                nextPageToken: "page-2",
                TestYoutubeData.Track("t1", "Track 1", duration: TimeSpan.FromMinutes(2))));
        var vm = harness.ViewModel;

        await vm.InitializeAsync();
        await vm.LoadMoreLikedAsync();

        Assert.True(vm.IsConnected);
        var likesShelf = Assert.Single(vm.Shelves, s => s.Key == "likes");
        Assert.False(likesShelf.CanLoadMore);
        Assert.Equal(2, likesShelf.Tracks.Count);
        Assert.Null(harness.YoutubeTracksStore.Get(DefaultUserId).NextPageToken);
    }

    [Fact]
    public async Task InitializeAsync_PersistsEnrichedTrackMetadataToStore()
    {
        using var harness = new YoutubeMusicTestHarness().AsAuthenticated(DefaultUserId);
        harness.YoutubeMusicService.DetailsById["t1"] = TestYoutubeData.Track(
            "t1", "Track 1", channelId: "ch-1", duration: TimeSpan.FromMinutes(4), viewCount: 1000);
        harness.OAuthTokenStore.Seed(DefaultUserId, "token");
        harness.YoutubeTracksStore.Seed(
            DefaultUserId,
            new CachedYoutubeTracks
            {
                Tracks = Enumerable.Range(1, 50)
                    .Select(i => TestYoutubeData.Track(
                        $"t{i}",
                        $"Track {i}",
                        channelId: i == 1 ? null : "ch-existing",
                        duration: i == 1 ? null : TimeSpan.FromMinutes(3)))
                    .ToList()
            });

        await harness.ViewModel.InitializeAsync();

        Assert.True(harness.YoutubeTracksStore.SaveCalls > 0);
        var savedFirst = harness.YoutubeTracksStore.Get(DefaultUserId).Tracks.First(t => t.Id == "t1");
        Assert.Equal(TimeSpan.FromMinutes(4), savedFirst.Duration);
        Assert.Equal("ch-1", savedFirst.ChannelId);
    }

    [Fact]
    public async Task InitializeAsync_EnrichesTracksBeyondFirst100()
    {
        using var harness = new YoutubeMusicTestHarness().AsAuthenticated(DefaultUserId);
        var tracks = new List<YoutubeTrack>();

        for (var i = 1; i <= 125; i++)
        {
            var id = $"t{i}";
            tracks.Add(TestYoutubeData.Track(id, $"Track {i}", channelId: null, duration: null));
            harness.YoutubeMusicService.DetailsById[id] = TestYoutubeData.Track(
                id, $"Track {i}", channelId: "ch-1", duration: TimeSpan.FromSeconds(180 + i));
        }

        harness.OAuthTokenStore.Seed(DefaultUserId, "token");
        harness.YoutubeTracksStore.Seed(DefaultUserId, new CachedYoutubeTracks { Tracks = tracks });

        await harness.ViewModel.InitializeAsync();

        var savedTracks = harness.YoutubeTracksStore.Get(DefaultUserId).Tracks;
        var track120 = savedTracks.First(t => t.Id == "t120");
        Assert.Equal(TimeSpan.FromSeconds(300), track120.Duration);
        Assert.All(savedTracks, t => Assert.NotNull(t.Duration));
    }

    [Fact]
    public async Task SearchAsync_CancelsPreviousSearchWhenNewQueryStarts()
    {
        var firstStarted = new TaskCompletionSource();
        var firstCancelled = new TaskCompletionSource<bool>();
        using var harness = new YoutubeMusicTestHarness().AsGuest();
        harness.YoutubeMusicService.OnSearch = async (query, ct) =>
        {
            if (query == "first")
            {
                firstStarted.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    firstCancelled.TrySetResult(true);
                    throw;
                }
            }

            return ([TestYoutubeData.Track("second-1", "Second Result")], null);
        };
        var vm = harness.ViewModel;

        vm.SearchQuery = "first";
        var firstTask = vm.SearchAsync();
        await firstStarted.Task;

        vm.SearchQuery = "second";
        await vm.SearchAsync();
        await firstTask;

        Assert.True(await firstCancelled.Task);
        Assert.False(vm.IsSearching);
        var result = Assert.Single(vm.SearchResults);
        Assert.Equal("second-1", result.Id);
    }

    [Fact]
    public async Task InitializeAsync_RefreshesPage1AndPrependsNewlyLikedTracksWhenCacheIsFull()
    {
        using var harness = new YoutubeMusicTestHarness().AsAuthenticated(DefaultUserId);
        harness.OAuthTokenStore.Seed(DefaultUserId, "token");
        var cachedTracks = Enumerable.Range(1, 50)
            .Select(i => TestYoutubeData.Track($"old-{i}", $"Old {i}", duration: TimeSpan.FromMinutes(3)))
            .ToList();
        harness.YoutubeTracksStore.Seed(
            DefaultUserId,
            new CachedYoutubeTracks
            {
                NextPageToken = "page-2",
                Tracks = cachedTracks
            });

        harness.YoutubeMusicService.LikedPages[string.Empty] = (
            [
                TestYoutubeData.Track("new-1", "Newest Like", duration: TimeSpan.FromMinutes(2)),
                TestYoutubeData.Track("old-1", "Old 1", duration: TimeSpan.FromMinutes(3))
            ],
            "page-1-next");

        await harness.ViewModel.InitializeAsync();

        var saved = harness.YoutubeTracksStore.Get(DefaultUserId);
        Assert.Equal(51, saved.Tracks.Count);
        Assert.Equal("new-1", saved.Tracks[0].Id);
        Assert.Equal("old-1", saved.Tracks[1].Id);
        Assert.Equal("page-2", saved.NextPageToken);
    }

    [Fact]
    public async Task InitializeAsync_IgnoresConcurrentReentrancy_AndRetryEnforcesRateLimit()
    {
        var gate = new TaskCompletionSource<(IReadOnlyList<YoutubeTrack>, string?)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var harness = new YoutubeMusicTestHarness().AsAuthenticated(DefaultUserId);
        harness.WithRateLimit(o => o.Search = new RateLimitRule { PermitLimit = 2, WindowSeconds = 600 });
        harness.OAuthTokenStore.Seed(DefaultUserId, "token");
        harness.YoutubeMusicService.OnGetLikedTracks = (_, _, _) =>
        {
            started.TrySetResult();
            return gate.Task;
        };

        var vm = harness.ViewModel;
        // InitializeAsync consumes search permit #1.
        var first = vm.InitializeAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // Second concurrent InitializeAsync and RetryExploreAsync must be ignored while loading.
        await vm.InitializeAsync();
        await vm.RetryExploreAsync();
        Assert.Equal(1, harness.YoutubeMusicService.GetLikedTracksCalls);

        gate.SetResult(([], null));
        await first;

        // First retry consumes search permit #2; second retry is rate limited.
        harness.YoutubeMusicService.OnGetLikedTracks = null;
        await vm.RetryExploreAsync();
        Assert.Null(vm.ExploreError);

        await vm.RetryExploreAsync();
        Assert.StartsWith("Too many requests", vm.ExploreError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAsync_RejectsOverlongQueryWithoutCallingService()
    {
        using var harness = new YoutubeMusicTestHarness().AsGuest();
        var called = false;
        harness.YoutubeMusicService.OnSearch = (_, _) =>
        {
            called = true;
            return Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>(([], null));
        };

        harness.ViewModel.SearchQuery = new string('x', SoundChanger.Core.Options.YoutubeApiOptions.MaxSearchQueryLength + 1);
        await harness.ViewModel.SearchAsync();

        Assert.False(called);
        Assert.NotNull(harness.ViewModel.SearchError);
        Assert.Contains("too long", harness.ViewModel.SearchError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InitializeAsync_RateLimitedWithoutYoutubeTokens_PreservesNeedsYoutubeConnection()
    {
        using var harness = new YoutubeMusicTestHarness()
            .AsAuthenticated(DefaultUserId)
            .WithRateLimit(o => o.Search = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        harness.ExhaustRateLimit(RateLimitedAction.Search);

        await harness.ViewModel.InitializeAsync();

        Assert.True(harness.ViewModel.NeedsYoutubeConnection);
        Assert.False(harness.ViewModel.IsConnected);
        Assert.StartsWith("Too many requests", harness.ViewModel.ExploreError, StringComparison.Ordinal);
    }
}

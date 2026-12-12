using SoundChanger.Core.Models;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Harnesses;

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
                ([YoutubeDataBuilder.Track("pub-1", "Public Song")], null));
        var vm = harness.ViewModel;

        await vm.InitializeAsync();

        Assert.True(vm.NeedsSignIn);
        Assert.True(vm.NeedsYoutubeConnection);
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
        Assert.Contains("expired or was invalid", vm.Error);

        await vm.InitializeAsync(auth: "disconnected", reason: null);
        Assert.Contains("disconnected", vm.StatusMessage);
        Assert.Null(vm.Error);
    }

    [Fact]
    public async Task LoadMoreLikedAsync_ClearsNextPageTokenWhenLastPageReached()
    {
        using var harness = new YoutubeMusicTestHarness().AsAuthenticated(DefaultUserId);
        harness.YoutubeMusicService.LikedPages["page-2"] = (
            [YoutubeDataBuilder.Track("t2", "Track 2", duration: TimeSpan.FromMinutes(3))],
            null);
        harness.NextPageTokens.NextPageToken = "page-2";
        harness.TokenStorage.Seed(DefaultUserId, "token");
        harness.YoutubeTracksStore.Seed(
            DefaultUserId,
            YoutubeDataBuilder.Saved(
                nextPageToken: "page-2",
                YoutubeDataBuilder.Track("t1", "Track 1", duration: TimeSpan.FromMinutes(2))));
        var vm = harness.ViewModel;

        await vm.InitializeAsync();
        await vm.LoadMoreLikedAsync();

        Assert.True(vm.IsConnected);
        Assert.Null(harness.NextPageTokens.NextPageToken);
        var likesShelf = Assert.Single(vm.Shelves, s => s.Key == "likes");
        Assert.False(likesShelf.CanLoadMore);
        Assert.Equal(2, likesShelf.Tracks.Count);
        Assert.Null(harness.YoutubeTracksStore.Get(DefaultUserId).NextPageToken);
    }

    [Fact]
    public async Task InitializeAsync_PersistsEnrichedTrackMetadataToStore()
    {
        using var harness = new YoutubeMusicTestHarness().AsAuthenticated(DefaultUserId);
        harness.YoutubeMusicService.DetailsById["t1"] = YoutubeDataBuilder.Track(
            "t1", "Track 1", channelId: "ch-1", duration: TimeSpan.FromMinutes(4), viewCount: 1000);
        harness.TokenStorage.Seed(DefaultUserId, "token");
        harness.YoutubeTracksStore.Seed(
            DefaultUserId,
            new SavedYoutubeTracks
            {
                Tracks = Enumerable.Range(1, 50)
                    .Select(i => YoutubeDataBuilder.Track(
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
            tracks.Add(YoutubeDataBuilder.Track(id, $"Track {i}", channelId: null, duration: null));
            harness.YoutubeMusicService.DetailsById[id] = YoutubeDataBuilder.Track(
                id, $"Track {i}", channelId: "ch-1", duration: TimeSpan.FromSeconds(180 + i));
        }

        harness.TokenStorage.Seed(DefaultUserId, "token");
        harness.YoutubeTracksStore.Seed(DefaultUserId, new SavedYoutubeTracks { Tracks = tracks });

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

            return ([YoutubeDataBuilder.Track("second-1", "Second Result")], null);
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
    public void Greeting_UsesInjectedTimeProvider()
    {
        var clock = TestOptions.Clock(new DateTimeOffset(2030, 1, 1, 9, 0, 0, TimeSpan.Zero));
        using var harness = new YoutubeMusicTestHarness(clock).AsGuest();

        Assert.Equal("Good morning", harness.ViewModel.Greeting);
    }
}

using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

public class YoutubeMusicViewModelTests
{
    private const string DefaultUserId = "google:user-1";

    [Fact]
    public async Task InitializeAsync_GuestState_RequiresSignInAndAllowsPublicSearch()
    {
        var musicService = new FakeYoutubeMusicService
        {
            OnSearch = (_, _) => Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>(
                ([new YoutubeTrack { Id = "pub-1", Title = "Public Song" }], null))
        };

        using var vm = new YoutubeMusicViewModel(
            musicService,
            new YoutubeNextPageTokenService(),
            new FakeTokenStorageService(),
            new FakeYoutubeTracksStore(),
            FakeUserContext.Guest(),
            TestRateLimiters.Disabled());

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
        var emptyGoogle = Microsoft.Extensions.Options.Options.Create(new SoundChanger.Core.Options.GoogleOAuthSettings());
        using var vm = new YoutubeMusicViewModel(
            new FakeYoutubeMusicService(),
            new YoutubeNextPageTokenService(),
            new FakeTokenStorageService(),
            new FakeYoutubeTracksStore(),
            FakeUserContext.Guest(),
            TestRateLimiters.Disabled(),
            emptyGoogle);

        await vm.InitializeAsync();

        Assert.False(vm.IsGoogleAuthConfigured);
        Assert.Contains("not configured", vm.HeaderMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InitializeAsync_SignedInWithoutYoutubeTokens_PromptsConnectYoutube()
    {
        using var vm = new YoutubeMusicViewModel(
            new FakeYoutubeMusicService(),
            new YoutubeNextPageTokenService(),
            new FakeTokenStorageService(),
            new FakeYoutubeTracksStore(),
            FakeUserContext.Authenticated(DefaultUserId),
            TestRateLimiters.Disabled());

        await vm.InitializeAsync();

        Assert.False(vm.NeedsSignIn);
        Assert.True(vm.NeedsYoutubeConnection);
        Assert.True(vm.NeedsAuthorization);
        Assert.Equal("Connect YouTube Music", vm.ConnectButtonLabel);
    }

    [Fact]
    public async Task InitializeAsync_AppliesSafeAuthFeedbackFromQuery()
    {
        using var vm = new YoutubeMusicViewModel(
            new FakeYoutubeMusicService(),
            new YoutubeNextPageTokenService(),
            new FakeTokenStorageService(),
            new FakeYoutubeTracksStore(),
            FakeUserContext.Authenticated(DefaultUserId),
            TestRateLimiters.Disabled());

        await vm.InitializeAsync(auth: "failed", reason: "state");
        Assert.Contains("expired or was invalid", vm.Error);

        await vm.InitializeAsync(auth: "disconnected", reason: null);
        Assert.Contains("disconnected", vm.StatusMessage);
        Assert.Null(vm.Error);
    }

    [Fact]
    public async Task LoadMoreLikedAsync_ClearsNextPageTokenWhenLastPageReached()
    {
        var musicService = new FakeYoutubeMusicService
        {
            LikedPages =
            {
                ["page-2"] = (
                    [new YoutubeTrack { Id = "t2", Title = "Track 2", CategoryId = "10", Duration = TimeSpan.FromMinutes(3), ChannelId = "ch-1" }],
                    null)
            }
        };
        var pageToken = new YoutubeNextPageTokenService { NextPageToken = "page-2" };
        var tokens = new FakeTokenStorageService();
        tokens.Seed(DefaultUserId, "token");
        var store = new FakeYoutubeTracksStore();
        store.Seed(DefaultUserId, new SavedYoutubeTracks
        {
            NextPageToken = "page-2",
            Tracks =
            {
                new YoutubeTrack { Id = "t1", Title = "Track 1", CategoryId = "10", Duration = TimeSpan.FromMinutes(2), ChannelId = "ch-1" }
            }
        });

        using var vm = new YoutubeMusicViewModel(
            musicService,
            pageToken,
            tokens,
            store,
            FakeUserContext.Authenticated(DefaultUserId),
            TestRateLimiters.Disabled());
        await vm.InitializeAsync();
        await vm.LoadMoreLikedAsync();

        Assert.True(vm.IsConnected);
        Assert.Null(pageToken.NextPageToken);
        var likesShelf = Assert.Single(vm.Shelves, s => s.Key == "likes");
        Assert.False(likesShelf.CanLoadMore);
        Assert.Equal(2, likesShelf.Tracks.Count);
        Assert.Null(store.Get(DefaultUserId).NextPageToken);
    }

    [Fact]
    public async Task InitializeAsync_PersistsEnrichedTrackMetadataToStore()
    {
        var musicService = new FakeYoutubeMusicService
        {
            DetailsById =
            {
                ["t1"] = new YoutubeTrack
                {
                    Id = "t1",
                    Title = "Track 1",
                    ChannelId = "ch-1",
                    ChannelTitle = "Artist",
                    CategoryId = "10",
                    Duration = TimeSpan.FromMinutes(4),
                    ViewCount = 1000
                }
            }
        };
        var pageToken = new YoutubeNextPageTokenService();
        var tokens = new FakeTokenStorageService();
        tokens.Seed(DefaultUserId, "token");
        var store = new FakeYoutubeTracksStore();
        store.Seed(DefaultUserId, new SavedYoutubeTracks
        {
            Tracks = Enumerable.Range(1, 50)
                .Select(i => new YoutubeTrack
                {
                    Id = $"t{i}",
                    Title = $"Track {i}",
                    CategoryId = "10",
                    Duration = i == 1 ? null : TimeSpan.FromMinutes(3),
                    ChannelId = i == 1 ? null : "ch-existing"
                })
                .ToList()
        });

        using var vm = new YoutubeMusicViewModel(
            musicService,
            pageToken,
            tokens,
            store,
            FakeUserContext.Authenticated(DefaultUserId),
            TestRateLimiters.Disabled());
        await vm.InitializeAsync();

        Assert.True(store.SaveCalls > 0);
        var savedFirst = store.Get(DefaultUserId).Tracks.First(t => t.Id == "t1");
        Assert.Equal(TimeSpan.FromMinutes(4), savedFirst.Duration);
        Assert.Equal("ch-1", savedFirst.ChannelId);
    }

    [Fact]
    public async Task InitializeAsync_EnrichesTracksBeyondFirst100()
    {
        var musicService = new FakeYoutubeMusicService();
        var tracks = new List<YoutubeTrack>();

        for (var i = 1; i <= 125; i++)
        {
            var id = $"t{i}";
            tracks.Add(new YoutubeTrack
            {
                Id = id,
                Title = $"Track {i}",
                CategoryId = "10",
                Duration = null,
                ChannelId = null
            });

            musicService.DetailsById[id] = new YoutubeTrack
            {
                Id = id,
                Title = $"Track {i}",
                CategoryId = "10",
                ChannelId = "ch-1",
                ChannelTitle = "Artist",
                Duration = TimeSpan.FromSeconds(180 + i)
            };
        }

        var tokens = new FakeTokenStorageService();
        tokens.Seed(DefaultUserId, "token");
        var store = new FakeYoutubeTracksStore();
        store.Seed(DefaultUserId, new SavedYoutubeTracks { Tracks = tracks });

        using var vm = new YoutubeMusicViewModel(
            musicService,
            new YoutubeNextPageTokenService(),
            tokens,
            store,
            FakeUserContext.Authenticated(DefaultUserId),
            TestRateLimiters.Disabled());

        await vm.InitializeAsync();

        var savedTracks = store.Get(DefaultUserId).Tracks;
        var track120 = savedTracks.First(t => t.Id == "t120");
        Assert.Equal(TimeSpan.FromSeconds(300), track120.Duration);
        Assert.All(savedTracks, t => Assert.NotNull(t.Duration));
    }

    [Fact]
    public async Task SearchAsync_CancelsPreviousSearchWhenNewQueryStarts()
    {
        var firstStarted = new TaskCompletionSource();
        var firstCancelled = new TaskCompletionSource<bool>();
        var musicService = new FakeYoutubeMusicService
        {
            OnSearch = async (query, ct) =>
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

                return ([new YoutubeTrack { Id = "second-1", Title = "Second Result" }], null);
            }
        };

        using var vm = new YoutubeMusicViewModel(
            musicService,
            new YoutubeNextPageTokenService(),
            new FakeTokenStorageService(),
            new FakeYoutubeTracksStore(),
            FakeUserContext.Guest(),
            TestRateLimiters.Disabled());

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
        var clock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 9, 0, 0, TimeSpan.Zero));
        using var vm = new YoutubeMusicViewModel(
            new FakeYoutubeMusicService(),
            new YoutubeNextPageTokenService(),
            new FakeTokenStorageService(),
            new FakeYoutubeTracksStore(),
            FakeUserContext.Guest(),
            TestRateLimiters.Disabled(),
            timeProvider: clock);

        Assert.Equal("Good morning", vm.Greeting);
    }

    private sealed class FakeYoutubeTracksStore : IYoutubeTracksStore
    {
        private readonly Dictionary<string, SavedYoutubeTracks> _byUser = new(StringComparer.Ordinal);
        public int SaveCalls { get; private set; }

        public void Seed(string userId, SavedYoutubeTracks tracks) => _byUser[userId] = tracks;

        public SavedYoutubeTracks Get(string userId) =>
            _byUser.TryGetValue(userId, out var stored) ? stored : new SavedYoutubeTracks();

        public Task<SavedYoutubeTracks> LoadAsync(string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Get(userId));

        public Task SaveAsync(string userId, SavedYoutubeTracks tracks, CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            _byUser[userId] = tracks;
            return Task.CompletedTask;
        }

        public Task ClearAsync(string userId, CancellationToken cancellationToken = default)
        {
            _byUser.Remove(userId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeYoutubeMusicService : IYoutubeMusicService
    {
        public Dictionary<string, (IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> LikedPages { get; } = new();
        public Dictionary<string, YoutubeTrack> DetailsById { get; } = new();
        public Func<string, CancellationToken, Task<(IReadOnlyList<YoutubeTrack>, string?)>>? OnSearch { get; set; }

        public Task AuthorizeAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<YoutubeTrack>> GetMostPopularTracksAsync(
            int maxResults = 30, string? regionCode = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<YoutubeTrack>>([]);

        public Task<IReadOnlyList<YoutubeTrack>> GetNewReleasesAsync(
            int maxResults = 24, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<YoutubeTrack>>([]);

        public Task<IReadOnlyList<YoutubeTrack>> GetChannelTracksAsync(
            string channelId, int maxResults = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<YoutubeTrack>>([]);

        public Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> SearchTracksAsync(
            string query, int maxResults = 25, string? pageToken = null, CancellationToken cancellationToken = default) =>
            OnSearch is not null
                ? OnSearch(query, cancellationToken)
                : Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>(([], null));

        public Task<IReadOnlyList<YoutubeTrack>> GetTracksByIdsAsync(
            IEnumerable<string> ids, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<YoutubeTrack> result = ids
                .Where(id => DetailsById.ContainsKey(id))
                .Select(id => DetailsById[id])
                .ToList();
            return Task.FromResult(result);
        }

        public Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> GetLikedTracksAsync(
            string? nextPageToken = null, int maxResults = 50, CancellationToken cancellationToken = default)
        {
            if (nextPageToken is not null && LikedPages.TryGetValue(nextPageToken, out var page))
            {
                return Task.FromResult(page);
            }

            return Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>(([], null));
        }
    }
}

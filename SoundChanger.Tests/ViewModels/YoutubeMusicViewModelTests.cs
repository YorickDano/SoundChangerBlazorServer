using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

public class YoutubeMusicViewModelTests
{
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
        var tokens = new FakeTokenStorageService { AccessToken = "token" };
        var store = new FakeYoutubeTracksStore
        {
            Stored = new SavedYoutubeTracks
            {
                NextPageToken = "page-2",
                Tracks =
                {
                    new YoutubeTrack { Id = "t1", Title = "Track 1", CategoryId = "10", Duration = TimeSpan.FromMinutes(2), ChannelId = "ch-1" }
                }
            }
        };

        using var vm = new YoutubeMusicViewModel(musicService, pageToken, tokens, store);
        await vm.InitializeAsync();
        await vm.LoadMoreLikedAsync();

        Assert.Null(pageToken.NextPageToken);
        var likesShelf = Assert.Single(vm.Shelves, s => s.Key == "likes");
        Assert.False(likesShelf.CanLoadMore);
        Assert.Equal(2, likesShelf.Tracks.Count);
        Assert.Null(store.Stored.NextPageToken);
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
        var tokens = new FakeTokenStorageService { AccessToken = "token" };
        var store = new FakeYoutubeTracksStore
        {
            Stored = new SavedYoutubeTracks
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
            }
        };

        using var vm = new YoutubeMusicViewModel(musicService, pageToken, tokens, store);
        await vm.InitializeAsync();

        Assert.True(store.SaveCalls > 0);
        var savedFirst = store.Stored.Tracks.First(t => t.Id == "t1");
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

        var store = new FakeYoutubeTracksStore
        {
            Stored = new SavedYoutubeTracks { Tracks = tracks }
        };

        using var vm = new YoutubeMusicViewModel(
            musicService,
            new YoutubeNextPageTokenService(),
            new FakeTokenStorageService { AccessToken = "token" },
            store);

        await vm.InitializeAsync();

        var track120 = store.Stored.Tracks.First(t => t.Id == "t120");
        Assert.Equal(TimeSpan.FromSeconds(300), track120.Duration);
        Assert.All(store.Stored.Tracks, t => Assert.NotNull(t.Duration));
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
            new FakeYoutubeTracksStore());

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
            clock);

        Assert.Equal("Good morning", vm.Greeting);
    }

    private sealed class FakeYoutubeTracksStore : IYoutubeTracksStore
    {
        public SavedYoutubeTracks Stored { get; set; } = new();
        public int SaveCalls { get; private set; }

        public Task<SavedYoutubeTracks> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Stored);

        public Task SaveAsync(SavedYoutubeTracks tracks, CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            Stored = tracks;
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

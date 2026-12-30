using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Builders;
using SoundChanger.Tests.Testing.Fakes;
using SoundChanger.Tests.Testing.Harnesses;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChanger.Tests.ViewModels;

public class YoutubeMusicViewModelTests
{
    private const string DefaultUserId = "google:user-1";

    [Fact]
    public async Task InitializeAsync_GuestState_RequiresSignInAndAllowsPublicSearch()
    {
        using var harness = new TestServiceContainer();
        harness.Catalog.OnSearch = (_, _, _, _) =>
            Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>(
                ([TestYoutubeData.Track("pub-1", "Public Song")], null));
        var vm = harness.Create<YoutubeMusicViewModel>();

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
        using var harness = new TestServiceContainer()
            .WithUnconfiguredGoogleOAuth();
        var vm = harness.Create<YoutubeMusicViewModel>();

        await vm.InitializeAsync();

        Assert.False(vm.IsGoogleAuthConfigured);
        Assert.Contains("not configured", vm.HeaderMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InitializeAsync_SignedInWithoutYoutubeTokens_PromptsConnectYoutube()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        var vm = harness.Create<YoutubeMusicViewModel>();

        await vm.InitializeAsync();

        Assert.False(vm.NeedsSignIn);
        Assert.True(vm.NeedsYoutubeConnection);
        Assert.True(vm.NeedsAuthorization);
        Assert.Equal("Connect YouTube Music", vm.ConnectButtonLabel);
    }

    [Fact]
    public async Task InitializeAsync_UnreadableTokens_PromptsReconnectWithoutShowingLikes()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        await harness.SeedOAuthTokensAsync(DefaultUserId, "unreadable", cancellationToken: TestContext.Current.CancellationToken);
        harness.Catalog.OnGetLikedTracks = (_, _, _) =>
            throw new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonNoTokens);
        var vm = harness.Create<YoutubeMusicViewModel>();

        await vm.InitializeAsync();

        Assert.True(vm.NeedsYoutubeConnection);
        Assert.Empty(vm.Shelves);
        Assert.Null(vm.HeroTrack);
    }

    [Fact]
    public async Task InitializeAsync_LikedUserFacingError_ShowsMessageAndStaysConnected()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        await harness.SeedOAuthTokensAsync(DefaultUserId, "token", cancellationToken: TestContext.Current.CancellationToken);
        var quotaMessage = YoutubeQuotaBudget.CreateUpstreamExhaustedException().Message;
        harness.Catalog.OnGetLikedTracks = (_, _, _) =>
            throw YoutubeQuotaBudget.CreateUpstreamExhaustedException();
        var vm = harness.Create<YoutubeMusicViewModel>();

        await vm.InitializeAsync();

        Assert.True(vm.IsConnected);
        Assert.False(vm.NeedsYoutubeConnection);
        Assert.Equal(quotaMessage, vm.ExploreError);
    }

    [Fact]
    public async Task InitializeAsync_ShowsConnect_WhenReauthorizationRequired()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        await harness.SeedOAuthTokensAsync(DefaultUserId, "token", cancellationToken: TestContext.Current.CancellationToken);
        harness.Catalog.OnGetLikedTracks = (_, _, _) =>
            throw new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonRevoked);
        var vm = harness.Create<YoutubeMusicViewModel>();

        await vm.InitializeAsync();

        Assert.True(vm.NeedsYoutubeConnection);
        Assert.Null(vm.ExploreError);
    }

    [Fact]
    public async Task InitializeAsync_PlainUnauthorizedAccessException_ShowsErrorNotConnect()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        await harness.SeedOAuthTokensAsync(DefaultUserId, "token", cancellationToken: TestContext.Current.CancellationToken);
        harness.Catalog.OnGetLikedTracks = (_, _, _) =>
            throw new UnauthorizedAccessException("Access to the path 'App_Data/youtube-cache.db' is denied.");
        var vm = harness.Create<YoutubeMusicViewModel>();

        await vm.InitializeAsync();

        Assert.True(vm.IsConnected);
        Assert.False(vm.NeedsYoutubeConnection);
        Assert.NotNull(vm.ExploreError);
    }

    [Fact]
    public async Task InitializeAsync_AppliesSafeAuthFeedbackFromQuery()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        var vm = harness.Create<YoutubeMusicViewModel>();

        await vm.InitializeAsync(auth: "failed", reason: "state");
        Assert.Contains("expired or was invalid", vm.ExploreError);

        await vm.InitializeAsync(auth: "failed", reason: "scope");
        Assert.Contains("Tick the YouTube checkbox", vm.ExploreError);

        await vm.InitializeAsync(auth: "failed", reason: "account");
        Assert.Contains("same Google account", vm.ExploreError);

        await vm.InitializeAsync(auth: "disconnected", reason: null);
        Assert.Contains("disconnected", vm.StatusMessage);
        Assert.Null(vm.ExploreError);
    }

    [Fact]
    public async Task InitializeAsync_LoadsFirstLikesPageOnly()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        await harness.SeedOAuthTokensAsync(DefaultUserId, "token", cancellationToken: TestContext.Current.CancellationToken);
        harness.Catalog.LikedPages[string.Empty] = (
            [TestYoutubeData.Track("t1", "Track 1", duration: TimeSpan.FromMinutes(2))],
            "page-2");
        harness.Catalog.LikedPages["page-2"] = (
            [TestYoutubeData.Track("t2", "Track 2", duration: TimeSpan.FromMinutes(3))],
            null);

        var vm = harness.Create<YoutubeMusicViewModel>();
        await vm.InitializeAsync();

        Assert.Equal(1, harness.Catalog.GetLikedTracksCalls);
        Assert.True(vm.IsConnected);
        var likesShelf = Assert.Single(vm.Shelves, s => s.Key == YoutubeExploreFeedBuilder.LikesShelfKey);
        Assert.Equal(["t1"], likesShelf.Tracks.Select(t => t.Id));
        Assert.True(likesShelf.CanLoadMore);
    }

    [Fact]
    public async Task LoadMoreLikedAsync_AppendsPageAndClearsTokenOnLastPage()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        await harness.SeedOAuthTokensAsync(DefaultUserId, "token", cancellationToken: TestContext.Current.CancellationToken);
        harness.Catalog.LikedPages[string.Empty] = (
            [TestYoutubeData.Track("t1", "Track 1", duration: TimeSpan.FromMinutes(2))],
            "page-2");
        harness.Catalog.LikedPages["page-2"] = (
            [TestYoutubeData.Track("t2", "Track 2", duration: TimeSpan.FromMinutes(3))],
            null);
        var vm = harness.Create<YoutubeMusicViewModel>();

        await vm.InitializeAsync();
        await vm.LoadMoreLikedAsync();

        Assert.True(vm.IsConnected);
        var likesShelf = Assert.Single(vm.Shelves, s => s.Key == YoutubeExploreFeedBuilder.LikesShelfKey);
        Assert.False(likesShelf.CanLoadMore);
        Assert.Equal(["t1", "t2"], likesShelf.Tracks.Select(t => t.Id));
    }

    [Fact]
    public async Task SearchAsync_CancelsPreviousSearchWhenNewQueryStarts()
    {
        var firstStarted = new TaskCompletionSource();
        var firstCancelled = new TaskCompletionSource<bool>();
        using var harness = new TestServiceContainer();
        harness.Catalog.OnSearch = async (query, _, _, ct) =>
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
        var vm = harness.Create<YoutubeMusicViewModel>();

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
    public async Task InitializeAsync_IgnoresConcurrentReentrancy_AndRetryEnforcesRateLimit()
    {
        var gate = new TaskCompletionSource<(IReadOnlyList<YoutubeTrack>, string?)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        harness.WithRateLimit(o => o.Search = new RateLimitRule { PermitLimit = 2, WindowSeconds = 600 });
        await harness.SeedOAuthTokensAsync(DefaultUserId, "token", cancellationToken: TestContext.Current.CancellationToken);
        harness.Catalog.OnGetLikedTracks = (_, _, _) =>
        {
            started.TrySetResult();
            return gate.Task;
        };

        var vm = harness.Create<YoutubeMusicViewModel>();
        // InitializeAsync consumes search permit #1.
        var first = vm.InitializeAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // Second concurrent InitializeAsync and RetryExploreAsync must be ignored while loading.
        await vm.InitializeAsync();
        await vm.RetryExploreAsync();
        Assert.Equal(1, harness.Catalog.GetLikedTracksCalls);

        gate.SetResult(([], null));
        await first;

        // First retry consumes search permit #2; second retry is rate limited.
        harness.Catalog.OnGetLikedTracks = null;
        await vm.RetryExploreAsync();
        Assert.Null(vm.ExploreError);

        await vm.RetryExploreAsync();
        Assert.StartsWith("Too many requests", vm.ExploreError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitializeAsync_WithoutYoutubeTokens_DoesNotConsumeSearchPermitAndPromptsConnect()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId))
            .WithRateLimit(o => o.Search = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        harness.ExhaustRateLimit(RateLimitedAction.Search);
        var vm = harness.Create<YoutubeMusicViewModel>();

        await vm.InitializeAsync();

        Assert.True(vm.NeedsYoutubeConnection);
        Assert.False(vm.IsConnected);
        Assert.Null(vm.ExploreError);
    }

    [Fact]
    public async Task LoadMoreLikedAsync_AppendsToExistingLikesShelfInPlace()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        await harness.SeedOAuthTokensAsync(DefaultUserId, "token", cancellationToken: TestContext.Current.CancellationToken);
        var track1 = TestYoutubeData.Track("t1", "Song 1");
        var track2 = TestYoutubeData.Track("t2", "Song 2");
        harness.Catalog.OnGetLikedTracks = (_, pageToken, _) =>
            Task.FromResult<(IReadOnlyList<YoutubeTrack>, string?)>(
                pageToken is null ? ([track1], "page-2") : ([track2], null));

        var vm = harness.Create<YoutubeMusicViewModel>();
        await vm.InitializeAsync();
        var shelfBefore = Assert.Single(vm.Shelves, s => s.Key == YoutubeExploreFeedBuilder.LikesShelfKey);
        Assert.True(shelfBefore.CanLoadMore);
        Assert.Single(shelfBefore.Tracks);

        await vm.LoadMoreLikedAsync();

        var shelfAfter = Assert.Single(vm.Shelves, s => s.Key == YoutubeExploreFeedBuilder.LikesShelfKey);
        Assert.Same(shelfBefore, shelfAfter);
        Assert.Equal(["t1", "t2"], shelfAfter.Tracks.Select(t => t.Id));
        Assert.False(shelfAfter.CanLoadMore);
    }

    [Fact]
    public async Task Explore_ShowsLikesShelfWithLoadMore_WhenFirstPageEmptyButHasToken()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        await harness.SeedOAuthTokensAsync(DefaultUserId, "token", cancellationToken: TestContext.Current.CancellationToken);
        var track1 = TestYoutubeData.Track("t1", "Older Music Track");
        harness.Catalog.LikedPages[string.Empty] = ([], "page-2");
        harness.Catalog.LikedPages["page-2"] = ([track1], null);

        var vm = harness.Create<YoutubeMusicViewModel>();
        await vm.InitializeAsync();

        Assert.False(vm.ShowEmptyLikes);
        var likesShelf = Assert.Single(vm.Shelves, s => s.Key == YoutubeExploreFeedBuilder.LikesShelfKey);
        Assert.Empty(likesShelf.Tracks);
        Assert.True(likesShelf.CanLoadMore);
        Assert.Equal("Older likes may include music", likesShelf.Subtitle);
        Assert.Equal("No music in your recent likes yet — load older likes.", likesShelf.EmptyMessage);

        await vm.LoadMoreLikedAsync();

        var updatedShelf = Assert.Single(vm.Shelves, s => s.Key == YoutubeExploreFeedBuilder.LikesShelfKey);
        Assert.Single(updatedShelf.Tracks);
        Assert.Equal("t1", updatedShelf.Tracks[0].Id);
        Assert.False(updatedShelf.CanLoadMore);
    }

    [Fact]
    public async Task Dispose_MidInitialize_ExitsCleanlyWithoutSpuriousError()
    {
        using var harness = new TestServiceContainer().WithUser(FakeUserContext.Authenticated(DefaultUserId));
        await harness.SeedOAuthTokensAsync(DefaultUserId, "token", cancellationToken: TestContext.Current.CancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<(IReadOnlyList<YoutubeTrack>, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Catalog.OnGetLikedTracks = (_, _, _) =>
        {
            started.TrySetResult();
            return gate.Task;
        };

        var vm = harness.Create<YoutubeMusicViewModel>();
        var initTask = vm.InitializeAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        vm.Dispose();
        gate.SetResult(([TestYoutubeData.Track("t1", "Song 1")], null));

        await initTask;

        Assert.Null(vm.ExploreError);
    }

    [Fact]
    public async Task LoadTrack_QueuesBackgroundDownloadWithoutNavigatingToStudio()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new TestServiceContainer();
        harness.Downloader.OnDownloadWithProgress = async (videoId, dir, _, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            var file = SoundChanger.Tests.Testing.Audio.AudioTestFiles.WriteWave(dir, $"{videoId}.wav", seconds: 0.5);
            return (new YoutubeTrack { Id = videoId, Title = "Queued Track" }, file);
        };

        var vm = harness.Create<YoutubeMusicViewModel>();
        var track = TestYoutubeData.Track("dQw4w9WgXcQ", "Queued Track");

        vm.LoadTrack(track);

        Assert.Null(harness.Navigation.LastNavigatedUri);
        Assert.Null(vm.DownloadError);
        Assert.NotNull(vm.LastSubmittedJob);
        Assert.NotNull(vm.TryGetActiveDownloadJob(track.Id));

        // Repeat click while active deduplicates without navigating or throwing.
        vm.LoadTrack(track);
        Assert.Null(harness.Navigation.LastNavigatedUri);

        gate.SetResult();
        var completed = await vm.LastSubmittedJob!.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        vm.SyncWorkspaceState();

        Assert.Equal(SoundChanger.Core.Jobs.AudioJobStatus.Completed, completed.Status);
        Assert.Null(harness.Navigation.LastNavigatedUri);
        Assert.Equal(1, harness.Downloader.DownloadCalls);
        Assert.NotNull(vm.TryGetLoadedTrackId(track.Id));
    }

    [Fact]
    public void LoadTrack_WhenRateLimited_ShowsDownloadErrorAndStaysOnPage()
    {
        using var harness = new TestServiceContainer()
            .WithRateLimit(o => o.Download = new RateLimitRule { PermitLimit = 1, WindowSeconds = 600 });
        harness.ExhaustRateLimit(RateLimitedAction.Download);

        var vm = harness.Create<YoutubeMusicViewModel>();
        vm.LoadTrack(TestYoutubeData.Track("dQw4w9WgXcQ", "Blocked Track"));

        Assert.Null(harness.Navigation.LastNavigatedUri);
        Assert.NotNull(vm.DownloadError);
        Assert.StartsWith("Too many requests", vm.DownloadError, StringComparison.Ordinal);
        Assert.Equal(0, harness.Downloader.DownloadCalls);
    }

    [Fact]
    public async Task SearchAsync_StaleSearchFailure_DoesNotSetErrorOrClearBusy()
    {
        var firstGate = new TaskCompletionSource<(IReadOnlyList<YoutubeTrack>, string?)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource<(IReadOnlyList<YoutubeTrack>, string?)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new TestServiceContainer();
        harness.Catalog.OnSearch = (query, _, _, _) =>
            query == "first" ? firstGate.Task : secondGate.Task;
        var vm = harness.Create<YoutubeMusicViewModel>();

        vm.SearchQuery = "first";
        var firstTask = vm.SearchAsync();

        vm.SearchQuery = "second";
        var secondTask = vm.SearchAsync();

        firstGate.SetException(new InvalidOperationException("stale search boom"));
        await firstTask;

        Assert.Null(vm.SearchError);
        Assert.True(vm.IsSearching);

        secondGate.SetResult(([TestYoutubeData.Track("second-1", "Second Result")], null));
        await secondTask;

        Assert.Null(vm.SearchError);
        Assert.False(vm.IsSearching);
        var result = Assert.Single(vm.SearchResults);
        Assert.Equal("second-1", result.Id);
    }
}

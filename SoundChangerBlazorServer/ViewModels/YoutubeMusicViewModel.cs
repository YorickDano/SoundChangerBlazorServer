using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Infrastructure.YouTube;
using SoundChangerBlazorServer.Models;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services.OAuth;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

public enum YoutubeConnectionState
{
    Loading,
    SignedOut,
    NeedsYoutubeConnection,
    Connected
}

/// <summary>
/// State and commands for the YouTube Music home page. Supports guest public
/// search, signed-in users without YouTube Music connected yet, and connected
/// users with per-user liked tracks and personalized recommendation shelves.
/// </summary>
public sealed class YoutubeMusicViewModel : PageViewModel
{
    private const int LikedBatchSize = 50;
    private const string MusicCategoryId = "10";
    private const int SearchPageSize = 25;

    private readonly IYoutubeMusicService _musicService;
    private readonly IOAuthTokenStore _tokenStore;
    private readonly IYoutubeTracksStore _tracksStore;
    private readonly NavigationManager _navigationManager;
    private readonly SignInNavigation _signIn;
    private readonly CircuitAntiforgeryToken? _antiforgeryToken;

    private readonly List<YoutubeTrack> _likedTracks = [];
    private readonly HashSet<string> _likedTrackIds = new(StringComparer.Ordinal);
    private readonly List<YoutubeTrack> _quickPicks = [];
    private readonly List<YoutubeMusicShelf> _shelves = [];
    private readonly List<YoutubeMusicShelf> _recommendationShelves = [];
    private readonly List<YoutubeTrack> _searchResults = [];

    private CancellationTokenSource? _searchCancellation;
    private CancellationToken _searchToken;
    private string? _likedNextPageToken;
    private string? _searchPageToken;
    private string? _lastSearchQuery;

    public YoutubeMusicViewModel(
        IYoutubeMusicService musicService,
        IOAuthTokenStore tokenStore,
        IYoutubeTracksStore tracksStore,
        IUserContext userContext,
        NavigationManager navigationManager,
        SignInNavigation signIn,
        ActionRateLimiter rateLimiter,
        IOptions<GoogleOAuthOptions>? googleOptions = null,
        CircuitAntiforgeryToken? antiforgeryToken = null,
        ILogger<YoutubeMusicViewModel>? logger = null)
        : base(rateLimiter, userContext, logger ?? NullLogger<YoutubeMusicViewModel>.Instance)
    {
        _musicService = musicService ?? throw new ArgumentNullException(nameof(musicService));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _tracksStore = tracksStore ?? throw new ArgumentNullException(nameof(tracksStore));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _signIn = signIn;
        _antiforgeryToken = antiforgeryToken;

        IsGoogleAuthConfigured = googleOptions?.Value.IsSignInConfigured == true;
    }

    public static IReadOnlyList<string> Genres { get; } =
    [
        "Pop", "Hip-hop", "Rock", "R&B", "Electronic", "Jazz", "Classical", "Lo-fi", "Chill", "Workout"
    ];

    public YoutubeConnectionState ConnectionState { get; private set; } = YoutubeConnectionState.Loading;

    public bool NeedsSignIn => ConnectionState == YoutubeConnectionState.SignedOut;

    public bool NeedsYoutubeConnection => ConnectionState == YoutubeConnectionState.NeedsYoutubeConnection;

    public bool NeedsAuthorization =>
        ConnectionState is YoutubeConnectionState.SignedOut or YoutubeConnectionState.NeedsYoutubeConnection;

    public bool IsConnected => ConnectionState == YoutubeConnectionState.Connected;

    public bool IsGoogleAuthConfigured { get; }

    public string? AntiforgeryRequestToken => _antiforgeryToken?.RequestToken;

    public bool IsExploreLoading { get; private set; }

    public bool IsSearching { get; private set; }

    public bool IsLoadingMoreSearch { get; private set; }

    public bool IsLoadingMoreLiked { get; private set; }

    public string? ExploreError { get; private set; }

    public string? StatusMessage { get; private set; }

    public string? SearchError { get; private set; }

    public string SearchQuery { get; set; } = string.Empty;

    public string? LastSearchQuery => _lastSearchQuery;

    public bool IsSearchActive => !string.IsNullOrWhiteSpace(_lastSearchQuery);

    public bool HasSearchResults => _searchResults.Count > 0;

    public bool CanLoadMoreSearchResults => !string.IsNullOrEmpty(_searchPageToken);

    public IReadOnlyList<YoutubeTrack> SearchResults => _searchResults;

    public IReadOnlyList<YoutubeTrack> QuickPicks => _quickPicks;

    public IReadOnlyList<YoutubeMusicShelf> Shelves => _shelves;

    public YoutubeTrack? HeroTrack { get; private set; }

    public string HeaderMessage => !IsGoogleAuthConfigured
        ? "Search YouTube Music below. Google sign-in is not configured on this server."
        : ConnectionState switch
        {
            YoutubeConnectionState.SignedOut => "Sign in with Google to unlock your likes and personalized picks.",
            YoutubeConnectionState.NeedsYoutubeConnection => "Connect your YouTube Music account to load your likes and personalized picks.",
            _ => "Your likes and picks based on the artists you keep coming back to."
        };

    public string ConnectButtonLabel => NeedsSignIn
        ? "Sign in with Google"
        : "Connect YouTube Music";

    public string LibrarySummary => ConnectionState switch
    {
        YoutubeConnectionState.SignedOut => "Sign in required",
        YoutubeConnectionState.NeedsYoutubeConnection => "Not connected",
        YoutubeConnectionState.Loading => "Loading…",
        _ => _likedTracks.Count == 1 ? "1 liked track" : $"{_likedTracks.Count} liked tracks"
    };

    public string SearchSummary => _searchResults.Count == 1
        ? "1 result"
        : $"{_searchResults.Count} results";

    public bool HasExploreContent =>
        HeroTrack is not null || _quickPicks.Count > 0 || _shelves.Count > 0;

    private bool CanLoadMoreLiked => !string.IsNullOrEmpty(_likedNextPageToken);

    private bool ShouldShowLikesShelf => _likedTracks.Count > 0 || CanLoadMoreLiked;

    public bool ShowEmptyLikes => IsConnected && !ShouldShowLikesShelf;

    public bool ShowNoContent => !IsExploreLoading && !IsSearchActive && !HasExploreContent;

    public void ApplyAuthFeedback(string? auth, string? reason)
    {
        if (string.IsNullOrWhiteSpace(auth))
        {
            return;
        }

        if (string.Equals(auth, OAuthCallbackFeedback.StatusOk, StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "YouTube Music connected.";
            return;
        }

        if (string.Equals(auth, OAuthCallbackFeedback.StatusDisconnected, StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "YouTube Music disconnected and your cached likes were cleared.";
            return;
        }

        if (string.Equals(auth, OAuthCallbackFeedback.StatusFailed, StringComparison.OrdinalIgnoreCase))
        {
            ExploreError = reason?.ToLowerInvariant() switch
            {
                OAuthCallbackFeedback.ReasonDenied => "YouTube Music authorization was cancelled.",
                OAuthCallbackFeedback.ReasonSignIn => "Sign in with Google before connecting YouTube Music.",
                OAuthCallbackFeedback.ReasonState => "The authorization session expired or was invalid. Please try again.",
                OAuthCallbackFeedback.ReasonConfig => "Google OAuth is not configured on this server.",
                OAuthCallbackFeedback.ReasonScope => "YouTube access was not granted. Tick the YouTube checkbox and try again.",
                OAuthCallbackFeedback.ReasonAccount => "Choose the same Google account you signed in with.",
                _ => "Could not complete YouTube Music authorization. Please try again."
            };
        }
    }

    public async Task RetryExploreAsync()
    {
        if (IsExploreLoading)
        {
            return;
        }

        await InitializeAsync();
    }

    public Task InitializeAsync(string? auth = null, string? reason = null) =>
        RunGuardedAsync(
            isBlocked: () => IsExploreLoading,
            setBusy: busy => IsExploreLoading = busy,
            token: DisposedToken,
            body: async ct =>
            {
                StatusMessage = null;
                ConnectionState = YoutubeConnectionState.Loading;
                ClearExplore();

                ApplyAuthFeedback(auth, reason);

                if (!UserContext.IsAuthenticated || string.IsNullOrWhiteSpace(UserContext.UserId))
                {
                    ConnectionState = YoutubeConnectionState.SignedOut;
                    return;
                }

                // Avoid burning a Search rate-limit permit when the user has not linked YouTube yet
                // (no YouTube Data API calls occur in that state).
                var hasTokens = await _tokenStore.HasTokensAsync(UserContext.UserId, ct);
                if (!hasTokens)
                {
                    ConnectionState = YoutubeConnectionState.NeedsYoutubeConnection;
                    return;
                }

                try
                {
                    EnsureAllowed(RateLimitedAction.Search);
                }
                catch (UserFacingException ex)
                {
                    ConnectionState = YoutubeConnectionState.Connected;
                    ExploreError = CombineErrors(ExploreError, ex.Message);
                    return;
                }

                try
                {
                    var connected = await LoadLikedTracksAsync(UserContext.UserId, ct);
                    ConnectionState = connected
                        ? YoutubeConnectionState.Connected
                        : YoutubeConnectionState.NeedsYoutubeConnection;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (YoutubeReauthorizationRequiredException)
                {
                    ClearExplore();
                    ConnectionState = YoutubeConnectionState.NeedsYoutubeConnection;
                    return;
                }
                catch (Exception ex)
                {
                    ConnectionState = YoutubeConnectionState.Connected;
                    var message = UiErrorFormatting.WithCorrelationId(
                        "Could not load your liked tracks. Please try again.",
                        out var correlationId);
                    Logger.LogWarning(ex, "Could not load liked tracks from YouTube Music (ref: {CorrelationId}).", correlationId);
                    ExploreError = CombineErrors(ExploreError, message);
                }

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                var recommendations = await BuildRecommendationShelvesAsync(ct);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                BuildExplore(recommendations);
            },
            setError: error => ExploreError = error is null ? null : CombineErrors(ExploreError, error),
            fallbackMessage: "Could not load YouTube Music. Please try again.");

    public Task ConnectAccountAsync()
    {
        if (NeedsSignIn)
        {
            return _signIn.SignInAsync("/youtubemusic");
        }

        _navigationManager.NavigateTo("/auth/youtube/connect", forceLoad: true);
        return Task.CompletedTask;
    }

    public Task SearchAsync()
    {
        var query = SearchQuery.Trim();

        if (string.IsNullOrWhiteSpace(query))
        {
            ClearSearch();
            return Task.CompletedTask;
        }

        try
        {
            YoutubeApiOptions.EnsureValidSearchQueryLength(query);
        }
        catch (UserFacingException ex)
        {
            SearchError = ex.Message;
            return Task.CompletedTask;
        }

        if (IsDisposed)
        {
            return Task.CompletedTask;
        }

        SearchQuery = query;
        _lastSearchQuery = query;
        _searchPageToken = null;
        _searchResults.Clear();

        CancelActiveSearch();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(DisposedToken);
        var searchToken = cancellation.Token;
        _searchCancellation = cancellation;
        _searchToken = searchToken;
        IsLoadingMoreSearch = false;

        return RunGuardedAsync(
            isBlocked: static () => false,
            setBusy: busy => IsSearching = busy,
            token: searchToken,
            body: async ct =>
            {
                var (tracks, nextPageToken) = await _musicService.SearchTracksAsync(
                    query,
                    SearchPageSize,
                    cancellationToken: ct);

                if (ct.IsCancellationRequested || !ReferenceEquals(_searchCancellation, cancellation))
                {
                    return;
                }

                _searchResults.AddRange(tracks);
                _searchPageToken = nextPageToken;
            },
            setError: error => SearchError = error,
            fallbackMessage: "Could not search YouTube Music right now. Please try again.",
            rateLimit: RateLimitedAction.Search,
            isCurrent: () => ReferenceEquals(_searchCancellation, cancellation));
    }

    public Task SearchGenreAsync(string genre)
    {
        if (string.IsNullOrWhiteSpace(genre))
        {
            return Task.CompletedTask;
        }

        SearchQuery = genre;
        return SearchAsync();
    }

    public Task LoadMoreSearchResultsAsync()
    {
        if (string.IsNullOrWhiteSpace(_lastSearchQuery) || string.IsNullOrEmpty(_searchPageToken))
        {
            return Task.CompletedTask;
        }

        var query = _lastSearchQuery;
        var pageToken = _searchPageToken;
        var cancellation = _searchCancellation;
        var searchToken = cancellation is not null ? _searchToken : DisposedToken;

        return RunGuardedAsync(
            isBlocked: () => IsLoadingMoreSearch,
            setBusy: busy => IsLoadingMoreSearch = busy,
            token: searchToken,
            body: async ct =>
            {
                var (tracks, nextPageToken) = await _musicService.SearchTracksAsync(
                    query,
                    SearchPageSize,
                    pageToken,
                    ct);

                if (ct.IsCancellationRequested || !ReferenceEquals(_searchCancellation, cancellation))
                {
                    return;
                }

                var existingIds = new HashSet<string>(_searchResults.Select(track => track.Id), StringComparer.Ordinal);
                foreach (var track in tracks)
                {
                    if (existingIds.Add(track.Id))
                    {
                        _searchResults.Add(track);
                    }
                }

                _searchPageToken = nextPageToken;
            },
            setError: error => SearchError = error,
            fallbackMessage: "Could not load more search results. Please try again.",
            rateLimit: RateLimitedAction.Search,
            isCurrent: () => ReferenceEquals(_searchCancellation, cancellation));
    }

    public void ClearSearch()
    {
        CancelActiveSearch();
        SearchQuery = string.Empty;
        _lastSearchQuery = null;
        _searchPageToken = null;
        _searchResults.Clear();
        SearchError = null;
        IsSearching = false;
        IsLoadingMoreSearch = false;
    }

    public Task LoadMoreLikedAsync()
    {
        if (!IsConnected
            || !UserContext.IsAuthenticated
            || string.IsNullOrWhiteSpace(UserContext.UserId)
            || string.IsNullOrEmpty(_likedNextPageToken))
        {
            return Task.CompletedTask;
        }

        var userId = UserContext.UserId;
        return RunGuardedAsync(
            isBlocked: () => IsLoadingMoreLiked,
            setBusy: busy => IsLoadingMoreLiked = busy,
            token: DisposedToken,
            body: async ct =>
            {
                var (tracks, nextPageToken) = await FetchLikedTracksPageAsync(userId, LikedBatchSize, ct);

                var addedTracks = new List<YoutubeTrack>(tracks.Count);
                foreach (var track in tracks)
                {
                    if (AddLikedTrack(track))
                    {
                        addedTracks.Add(track);
                    }
                }

                // Always update the page token so reaching the final page clears CanLoadMore.
                _likedNextPageToken = string.IsNullOrWhiteSpace(nextPageToken)
                    ? null
                    : nextPageToken;

                await SaveLikedTracksAsync(userId, ct);

                UpdateLikesShelfInPlace(addedTracks);
            },
            setError: error => ExploreError = error,
            fallbackMessage: "Could not load more liked tracks. Please try again.",
            rateLimit: RateLimitedAction.Search,
            handleException: ex =>
            {
                if (ex is not YoutubeReauthorizationRequiredException)
                {
                    return false;
                }

                ClearExplore();
                ConnectionState = YoutubeConnectionState.NeedsYoutubeConnection;
                return true;
            });
    }

    protected override void OnDisposing() => CancelActiveSearch();

    private void CancelActiveSearch()
    {
        var previous = _searchCancellation;
        _searchCancellation = null;
        _searchToken = default;

        if (previous is null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            previous.Dispose();
        }
    }

    private async Task<bool> LoadLikedTracksAsync(string userId, CancellationToken cancellationToken)
    {
        if (!await _tokenStore.HasTokensAsync(userId, cancellationToken))
        {
            return false;
        }

        var saved = await _tracksStore.LoadAsync(userId, cancellationToken);

        foreach (var track in saved.Tracks)
        {
            if (string.Equals(track.CategoryId, MusicCategoryId, StringComparison.Ordinal))
            {
                AddLikedTrack(track);
            }
        }

        _likedNextPageToken = saved.NextPageToken;

        // Always refresh page 1 (1 quota unit) so newly liked tracks appear without waiting
        // for cache eviction, prepending any unseen IDs ahead of cached tracks.
        var cachedCount = _likedTracks.Count;
        var (firstPageTracks, firstPageNextToken) = await _musicService.GetLikedTracksAsync(
            userId,
            LikedBatchSize,
            pageToken: null,
            cancellationToken);

        var prependedCount = 0;
        foreach (var track in firstPageTracks)
        {
            if (string.IsNullOrWhiteSpace(track.Id))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(track.CategoryId)
                && !string.Equals(track.CategoryId, MusicCategoryId, StringComparison.Ordinal))
            {
                continue;
            }

            if (_likedTrackIds.Add(track.Id))
            {
                _likedTracks.Insert(prependedCount++, track);
            }
        }

        var normalizedFirstPageNextToken = string.IsNullOrWhiteSpace(firstPageNextToken)
            ? null
            : firstPageNextToken;

        var allFirstPageNew = prependedCount > 0 && prependedCount >= firstPageTracks.Count;
        if (cachedCount == 0
            || (string.IsNullOrEmpty(_likedNextPageToken)
                && normalizedFirstPageNextToken is not null
                && (cachedCount < LikedBatchSize || allFirstPageNew)))
        {
            _likedNextPageToken = normalizedFirstPageNextToken;
        }

        var needsSave = prependedCount > 0
                        || !string.Equals(saved.NextPageToken, _likedNextPageToken, StringComparison.Ordinal);

        if (needsSave)
        {
            await SaveLikedTracksAsync(userId, cancellationToken);
        }

        return true;
    }

    private Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> FetchLikedTracksPageAsync(
        string userId,
        int maxResults,
        CancellationToken cancellationToken) =>
        _musicService.GetLikedTracksAsync(userId, maxResults, _likedNextPageToken, cancellationToken);

    private async Task<List<YoutubeMusicShelf>> BuildRecommendationShelvesAsync(CancellationToken cancellationToken)
    {
        var seeds = YoutubeExploreFeedBuilder.SelectRecommendationSeeds(_likedTracks);
        if (seeds.Count == 0)
        {
            return [];
        }

        var tasks = seeds
            .Select(seed => BuildRecommendationShelfAsync(seed, cancellationToken))
            .ToList();

        var shelves = await Task.WhenAll(tasks);

        return shelves
            .Where(shelf => shelf is not null)
            .Cast<YoutubeMusicShelf>()
            .ToList();
    }

    private async Task<YoutubeMusicShelf?> BuildRecommendationShelfAsync(
        YoutubeChannelSeed seed,
        CancellationToken cancellationToken)
    {
        try
        {
            var tracks = await _musicService.GetChannelTracksAsync(
                seed.ChannelId,
                YoutubeExploreFeedBuilder.RecommendationCount,
                cancellationToken);

            return YoutubeExploreFeedBuilder.BuildRecommendationShelf(seed, tracks, _likedTrackIds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Could not build recommendations for channel '{ChannelId}'.", seed.ChannelId);
            return null;
        }
    }

    private void ClearExplore()
    {
        HeroTrack = null;
        _quickPicks.Clear();
        _shelves.Clear();
        _recommendationShelves.Clear();
        _likedTracks.Clear();
        _likedTrackIds.Clear();
        _likedNextPageToken = null;
    }

    private void BuildExplore(IReadOnlyList<YoutubeMusicShelf> recommendations)
    {
        _recommendationShelves.Clear();
        _recommendationShelves.AddRange(recommendations);

        HeroTrack = YoutubeExploreFeedBuilder.SelectHeroTrack(_recommendationShelves, _likedTracks);

        _quickPicks.Clear();
        _quickPicks.AddRange(YoutubeExploreFeedBuilder.BuildQuickPicks(_likedTracks, _recommendationShelves));

        _shelves.Clear();

        if (ShouldShowLikesShelf)
        {
            _shelves.Add(YoutubeExploreFeedBuilder.CreateLikesShelf(
                _likedTracks,
                CanLoadMoreLiked));
        }

        _shelves.AddRange(_recommendationShelves);
    }

    private void UpdateLikesShelfInPlace(IReadOnlyList<YoutubeTrack> addedTracks)
    {
        var likesIndex = _shelves.FindIndex(shelf =>
            string.Equals(shelf.Key, YoutubeExploreFeedBuilder.LikesShelfKey, StringComparison.Ordinal));

        if (ShouldShowLikesShelf)
        {
            if (likesIndex >= 0)
            {
                _shelves[likesIndex].AppendTracks(
                    addedTracks,
                    CanLoadMoreLiked,
                    YoutubeExploreFeedBuilder.FormatLikesSubtitle(_likedTracks.Count));
            }
            else
            {
                _shelves.Insert(0, YoutubeExploreFeedBuilder.CreateLikesShelf(_likedTracks, CanLoadMoreLiked));
            }
        }
        else if (likesIndex >= 0)
        {
            _shelves.RemoveAt(likesIndex);
        }

        if (HeroTrack is null)
        {
            HeroTrack = _likedTracks.FirstOrDefault();
        }

        if (_quickPicks.Count < YoutubeExploreFeedBuilder.QuickPickCount)
        {
            _quickPicks.Clear();
            _quickPicks.AddRange(YoutubeExploreFeedBuilder.BuildQuickPicks(_likedTracks, _recommendationShelves));
        }
    }

    private bool AddLikedTrack(YoutubeTrack track)
    {
        if (string.IsNullOrWhiteSpace(track.Id) || !_likedTrackIds.Add(track.Id))
        {
            return false;
        }

        _likedTracks.Add(track);
        return true;
    }

    private Task SaveLikedTracksAsync(string userId, CancellationToken cancellationToken) =>
        _tracksStore.SaveAsync(
            userId,
            new CachedYoutubeTracks
            {
                NextPageToken = _likedNextPageToken,
                Tracks = [.. _likedTracks]
            },
            cancellationToken);

    private static string? CombineErrors(params string?[] errors)
    {
        var messages = errors
            .Where(error => !string.IsNullOrWhiteSpace(error))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return messages.Length == 0 ? null : string.Join(" ", messages);
    }
}

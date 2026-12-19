using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Models;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Models;
using SoundChangerBlazorServer.Security;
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
public sealed class YoutubeMusicViewModel : IDisposable
{
    private const int LikedBatchSize = 50;
    private const string MusicCategoryId = "10";
    private const int SearchPageSize = 25;

    private readonly IYoutubeMusicService _musicService;
    private readonly IOAuthTokenStore _tokenStore;
    private readonly IYoutubeTracksStore _tracksStore;
    private readonly IUserContext _userContext;
    private readonly NavigationManager _navigationManager;
    private readonly CircuitAntiforgeryToken? _antiforgeryToken;
    private readonly ILogger<YoutubeMusicViewModel> _logger;
    private readonly ActionRateLimiter _rateLimiter;
    private readonly ViewModelCancellation _lifetime = new();

    private readonly List<YoutubeTrack> _likedTracks = [];
    private readonly HashSet<string> _likedTrackIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _attemptedEnrichmentIds = new(StringComparer.Ordinal);
    private readonly List<YoutubeTrack> _quickPicks = [];
    private readonly List<YoutubeMusicShelf> _shelves = [];
    private readonly List<YoutubeMusicShelf> _recommendationShelves = [];
    private readonly List<YoutubeTrack> _searchResults = [];

    private CancellationTokenSource? _searchCancellation;
    private string? _likedNextPageToken;
    private string? _searchPageToken;
    private string? _lastSearchQuery;

    public YoutubeMusicViewModel(
        IYoutubeMusicService musicService,
        IOAuthTokenStore tokenStore,
        IYoutubeTracksStore tracksStore,
        IUserContext userContext,
        NavigationManager navigationManager,
        ActionRateLimiter rateLimiter,
        IOptions<GoogleOAuthOptions>? googleOptions = null,
        CircuitAntiforgeryToken? antiforgeryToken = null,
        ILogger<YoutubeMusicViewModel>? logger = null)
    {
        _musicService = musicService ?? throw new ArgumentNullException(nameof(musicService));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _tracksStore = tracksStore ?? throw new ArgumentNullException(nameof(tracksStore));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _antiforgeryToken = antiforgeryToken;
        _logger = logger ?? NullLogger<YoutubeMusicViewModel>.Instance;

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

    public bool ShowEmptyLikes => IsConnected && _likedTracks.Count == 0;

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

    public async Task InitializeAsync(string? auth = null, string? reason = null)
    {
        if (IsExploreLoading)
        {
            return;
        }

        IsExploreLoading = true;
        ExploreError = null;
        StatusMessage = null;
        ConnectionState = YoutubeConnectionState.Loading;
        HeroTrack = null;
        _quickPicks.Clear();
        _shelves.Clear();
        _recommendationShelves.Clear();
        _likedTracks.Clear();
        _likedTrackIds.Clear();
        _attemptedEnrichmentIds.Clear();
        _likedNextPageToken = null;

        ApplyAuthFeedback(auth, reason);

        try
        {
            if (!_userContext.IsAuthenticated || string.IsNullOrWhiteSpace(_userContext.UserId))
            {
                ConnectionState = YoutubeConnectionState.SignedOut;
                return;
            }

            // Avoid burning a Search rate-limit permit when the user has not linked YouTube yet
            // (no YouTube Data API calls occur in that state).
            var hasTokens = await _tokenStore.GetTokensAsync(_userContext.UserId, _lifetime.Token) is not null;
            if (!hasTokens)
            {
                ConnectionState = YoutubeConnectionState.NeedsYoutubeConnection;
                return;
            }

            try
            {
                _rateLimiter.EnsureAllowed(RateLimitedAction.Search, _userContext.Current);
            }
            catch (UserFacingException ex)
            {
                ConnectionState = YoutubeConnectionState.Connected;
                ExploreError = CombineErrors(ExploreError, ex.UserMessage);
                return;
            }

            try
            {
                var connected = await LoadLikedTracksAsync(_userContext.UserId, _lifetime.Token);
                ConnectionState = connected
                    ? YoutubeConnectionState.Connected
                    : YoutubeConnectionState.NeedsYoutubeConnection;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (IsAuthorizationError(ex))
            {
                ConnectionState = YoutubeConnectionState.NeedsYoutubeConnection;
            }
            catch (Exception ex)
            {
                ConnectionState = YoutubeConnectionState.Connected;
                var message = UiErrorFormatting.WithCorrelationId(
                    "Could not load your liked tracks. Please try again.",
                    out var correlationId);
                _logger.LogWarning(ex, "Could not load liked tracks from YouTube Music (ref: {CorrelationId}).", correlationId);
                ExploreError = CombineErrors(ExploreError, message);
            }

            var recommendations = await BuildRecommendationShelvesAsync(_lifetime.Token);
            if (_lifetime.IsCancellationRequested)
            {
                return;
            }

            BuildExplore(recommendations);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            var message = UiErrorFormatting.WithCorrelationId(
                "Could not load YouTube Music. Please try again.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not initialize YouTube Music explore page (ref: {CorrelationId}).", correlationId);
            ExploreError = CombineErrors(ExploreError, message);
        }
        finally
        {
            IsExploreLoading = false;
        }
    }

    public Task ConnectAccountAsync()
    {
        var target = NeedsSignIn
            ? "/auth/google/login?returnUrl=" + Uri.EscapeDataString("/youtubemusic")
            : "/auth/youtube/connect";
        _navigationManager.NavigateTo(target, forceLoad: true);
        return Task.CompletedTask;
    }

    public async Task SearchAsync()
    {
        var query = SearchQuery.Trim();

        if (string.IsNullOrWhiteSpace(query))
        {
            ClearSearch();
            return;
        }

        try
        {
            YoutubeApiOptions.EnsureValidSearchQueryLength(query);
        }
        catch (UserFacingException ex)
        {
            SearchError = ex.UserMessage;
            return;
        }

        SearchQuery = query;
        _lastSearchQuery = query;
        _searchPageToken = null;
        _searchResults.Clear();
        SearchError = null;

        CancelActiveSearch();
        var cancellation = _lifetime.CreateLinked(CancellationToken.None);
        _searchCancellation = cancellation;

        IsSearching = true;
        IsLoadingMoreSearch = false;

        try
        {
            _rateLimiter.EnsureAllowed(RateLimitedAction.Search, _userContext.Current);
            var (tracks, nextPageToken) = await _musicService.SearchTracksAsync(
                query,
                SearchPageSize,
                cancellationToken: cancellation.Token);

            if (cancellation.IsCancellationRequested || !ReferenceEquals(_searchCancellation, cancellation))
            {
                return;
            }

            _searchResults.AddRange(tracks);
            _searchPageToken = nextPageToken;
        }
        catch (OperationCanceledException)
        {
            // A newer search replaced this one or the component was disposed.
        }
        catch (UserFacingException ex)
        {
            SearchError = ex.UserMessage;
        }
        catch (Exception ex)
        {
            if (!cancellation.IsCancellationRequested && ReferenceEquals(_searchCancellation, cancellation))
            {
                SearchError = UiErrorFormatting.WithCorrelationId(
                    "Could not search YouTube Music right now. Please try again.",
                    out var correlationId);
                _logger.LogWarning(ex, "YouTube Music search failed ({QuerySummary}, ref: {CorrelationId}).", LogRedaction.Summarize(query), correlationId);
            }
        }
        finally
        {
            if (ReferenceEquals(_searchCancellation, cancellation))
            {
                IsSearching = false;
            }
        }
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

    public async Task LoadMoreSearchResultsAsync()
    {
        if (IsLoadingMoreSearch
            || string.IsNullOrWhiteSpace(_lastSearchQuery)
            || string.IsNullOrEmpty(_searchPageToken))
        {
            return;
        }

        var query = _lastSearchQuery;
        var pageToken = _searchPageToken;
        var cancellation = _searchCancellation;

        IsLoadingMoreSearch = true;
        SearchError = null;

        try
        {
            _rateLimiter.EnsureAllowed(RateLimitedAction.Search, _userContext.Current);
            var (tracks, nextPageToken) = await _musicService.SearchTracksAsync(
                query,
                SearchPageSize,
                pageToken,
                cancellation?.Token ?? _lifetime.Token);

            if (cancellation?.IsCancellationRequested == true
                || !ReferenceEquals(_searchCancellation, cancellation))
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
        }
        catch (OperationCanceledException)
        {
            // Search was replaced or cleared.
        }
        catch (UserFacingException ex)
        {
            SearchError = ex.UserMessage;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_searchCancellation, cancellation))
            {
                SearchError = UiErrorFormatting.WithCorrelationId(
                    "Could not load more search results. Please try again.",
                    out var correlationId);
                _logger.LogWarning(ex, "Could not load more search results ({QuerySummary}, ref: {CorrelationId}).", LogRedaction.Summarize(query), correlationId);
            }
        }
        finally
        {
            if (ReferenceEquals(_searchCancellation, cancellation))
            {
                IsLoadingMoreSearch = false;
            }
        }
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

    public async Task LoadMoreLikedAsync()
    {
        if (IsLoadingMoreLiked
            || !IsConnected
            || !_userContext.IsAuthenticated
            || string.IsNullOrWhiteSpace(_userContext.UserId)
            || string.IsNullOrEmpty(_likedNextPageToken))
        {
            return;
        }

        IsLoadingMoreLiked = true;
        ExploreError = null;

        try
        {
            _rateLimiter.EnsureAllowed(RateLimitedAction.Search, _userContext.Current);
            var (tracks, nextPageToken) = await FetchLikedTracksPageAsync(LikedBatchSize, _lifetime.Token);

            foreach (var track in tracks)
            {
                AddLikedTrack(track);
            }

            // Always update the page token so reaching the final page clears CanLoadMore.
            _likedNextPageToken = string.IsNullOrWhiteSpace(nextPageToken)
                ? null
                : nextPageToken;

            await EnrichLikedTracksAsync(_lifetime.Token);
            await SaveLikedTracksAsync(_userContext.UserId, _lifetime.Token);

            UpdateLikesShelfInPlace();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (IsAuthorizationError(ex))
        {
            ConnectionState = YoutubeConnectionState.NeedsYoutubeConnection;
        }
        catch (UserFacingException ex)
        {
            ExploreError = ex.UserMessage;
        }
        catch (Exception ex)
        {
            ExploreError = UiErrorFormatting.WithCorrelationId(
                "Could not load more liked tracks. Please try again.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not load more liked tracks (ref: {CorrelationId}).", correlationId);
        }
        finally
        {
            IsLoadingMoreLiked = false;
        }
    }

    public void Dispose()
    {
        CancelActiveSearch();
        _lifetime.Dispose();
    }

    private void CancelActiveSearch()
    {
        var previous = _searchCancellation;
        _searchCancellation = null;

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
        var tokens = await _tokenStore.GetTokensAsync(userId, cancellationToken);

        if (tokens is null || (string.IsNullOrEmpty(tokens.AccessToken) && string.IsNullOrEmpty(tokens.RefreshToken)))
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

        var enriched = await EnrichLikedTracksAsync(cancellationToken);
        if (needsSave || enriched)
        {
            await SaveLikedTracksAsync(userId, cancellationToken);
        }

        return true;
    }

    private Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> FetchLikedTracksPageAsync(
        int maxResults,
        CancellationToken cancellationToken) =>
        _musicService.GetLikedTracksAsync(maxResults, _likedNextPageToken, cancellationToken);

    private async Task<bool> EnrichLikedTracksAsync(CancellationToken cancellationToken)
    {
        var missingDetails = _likedTracks
            .Where(track =>
                (track.Duration is null || string.IsNullOrWhiteSpace(track.ChannelId))
                && !_attemptedEnrichmentIds.Contains(track.Id))
            .ToList();

        if (missingDetails.Count == 0)
        {
            return false;
        }

        try
        {
            var details = await _musicService.GetTracksByIdsAsync(
                missingDetails.Select(track => track.Id),
                cancellationToken);

            foreach (var track in missingDetails)
            {
                _attemptedEnrichmentIds.Add(track.Id);
            }

            if (details.Count == 0)
            {
                return false;
            }

            var byId = new Dictionary<string, YoutubeTrack>(details.Count, StringComparer.Ordinal);
            foreach (var detail in details)
            {
                byId[detail.Id] = detail;
            }

            var updated = false;
            for (var index = 0; index < _likedTracks.Count; index++)
            {
                if (byId.TryGetValue(_likedTracks[index].Id, out var detail))
                {
                    _likedTracks[index] = _likedTracks[index].MergeWith(detail);
                    updated = true;
                }
            }

            return updated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not enrich liked tracks metadata.");
            return false;
        }
    }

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
            _logger.LogDebug(ex, "Could not build recommendations for channel '{ChannelId}'.", seed.ChannelId);
            return null;
        }
    }

    private void BuildExplore(IReadOnlyList<YoutubeMusicShelf> recommendations)
    {
        _recommendationShelves.Clear();
        _recommendationShelves.AddRange(recommendations);

        HeroTrack = YoutubeExploreFeedBuilder.SelectHeroTrack(_recommendationShelves, _likedTracks);

        _quickPicks.Clear();
        _quickPicks.AddRange(YoutubeExploreFeedBuilder.BuildQuickPicks(_likedTracks, _recommendationShelves));

        _shelves.Clear();

        if (_likedTracks.Count > 0)
        {
            _shelves.Add(YoutubeExploreFeedBuilder.CreateLikesShelf(
                _likedTracks,
                !string.IsNullOrEmpty(_likedNextPageToken)));
        }

        _shelves.AddRange(_recommendationShelves);
    }

    private void UpdateLikesShelfInPlace()
    {
        var likesIndex = _shelves.FindIndex(shelf =>
            string.Equals(shelf.Key, YoutubeExploreFeedBuilder.LikesShelfKey, StringComparison.Ordinal));

        if (_likedTracks.Count > 0)
        {
            var likesShelf = YoutubeExploreFeedBuilder.CreateLikesShelf(
                _likedTracks,
                !string.IsNullOrEmpty(_likedNextPageToken));
            if (likesIndex >= 0)
            {
                _shelves[likesIndex] = likesShelf;
            }
            else
            {
                _shelves.Insert(0, likesShelf);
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

    private void AddLikedTrack(YoutubeTrack track)
    {
        if (string.IsNullOrWhiteSpace(track.Id) || !_likedTrackIds.Add(track.Id))
        {
            return;
        }

        _likedTracks.Add(track);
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

    private static bool IsAuthorizationError(Exception exception) =>
        exception is UnauthorizedAccessException
        || exception is GoogleOAuthException { IsInvalidGrant: true }
        || exception.Message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase);

    private static string? CombineErrors(params string?[] errors)
    {
        var messages = errors
            .Where(error => !string.IsNullOrWhiteSpace(error))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return messages.Length == 0 ? null : string.Join(" ", messages);
    }
}

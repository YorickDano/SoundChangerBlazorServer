using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Models;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Models;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// State and commands for the YouTube Music home page. Supports guest public
/// search, signed-in users without YouTube Music connected yet, and connected
/// users with per-user liked tracks and personalized recommendation shelves.
/// </summary>
public sealed class YoutubeMusicViewModel : IDisposable
{
    private const int LikedBatchSize = 50;
    private const string MusicCategoryId = "10";
    private const string LikesShelfKey = "likes";
    private const int RecommendationCount = 30;
    private const int MaxRecommendationShelves = 4;
    private const int SearchPageSize = 25;
    private const int QuickPickCount = 8;

    private readonly IYoutubeMusicService _musicService;
    private readonly INextPageTokenService _nextPageTokenService;
    private readonly ITokenStorageService _tokenStorage;
    private readonly IYoutubeTracksStore _tracksStore;
    private readonly IUserContext _userContext;
    private readonly CircuitAntiforgeryToken? _antiforgeryToken;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<YoutubeMusicViewModel> _logger;
    private readonly ActionRateLimiter _rateLimiter;

    private readonly List<YoutubeTrack> _likedTracks = [];
    private readonly HashSet<string> _likedTrackIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _attemptedEnrichmentIds = new(StringComparer.Ordinal);
    private readonly List<YoutubeTrack> _quickPicks = [];
    private readonly List<YoutubeMusicShelf> _shelves = [];
    private readonly List<YoutubeMusicShelf> _recommendationShelves = [];
    private readonly List<YoutubeTrack> _searchResults = [];

    private CancellationTokenSource? _searchCancellation;
    private string? _searchPageToken;
    private string? _lastSearchQuery;

    public YoutubeMusicViewModel(
        IYoutubeMusicService musicService,
        INextPageTokenService nextPageTokenService,
        ITokenStorageService tokenStorage,
        IYoutubeTracksStore tracksStore,
        IUserContext userContext,
        ActionRateLimiter rateLimiter,
        IOptions<GoogleOAuthSettings>? googleSettings = null,
        CircuitAntiforgeryToken? antiforgeryToken = null,
        TimeProvider? timeProvider = null,
        ILogger<YoutubeMusicViewModel>? logger = null)
    {
        _musicService = musicService ?? throw new ArgumentNullException(nameof(musicService));
        _nextPageTokenService = nextPageTokenService ?? throw new ArgumentNullException(nameof(nextPageTokenService));
        _tokenStorage = tokenStorage ?? throw new ArgumentNullException(nameof(tokenStorage));
        _tracksStore = tracksStore ?? throw new ArgumentNullException(nameof(tracksStore));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _antiforgeryToken = antiforgeryToken;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<YoutubeMusicViewModel>.Instance;

        var oauth = googleSettings?.Value;
        IsGoogleAuthConfigured = oauth is null
            || (!string.IsNullOrWhiteSpace(oauth.ClientId)
                && !string.IsNullOrWhiteSpace(oauth.ClientSecret));
    }

    public static IReadOnlyList<string> Genres { get; } =
    [
        "Pop", "Hip-hop", "Rock", "R&B", "Electronic", "Jazz", "Classical", "Lo-fi", "Chill", "Workout"
    ];

    public bool NeedsSignIn { get; private set; }

    public bool NeedsYoutubeConnection { get; private set; }

    public bool NeedsAuthorization => NeedsSignIn || NeedsYoutubeConnection;

    public bool IsConnected => !NeedsSignIn && !NeedsYoutubeConnection;

    public bool IsGoogleAuthConfigured { get; }

    public string? AntiforgeryRequestToken => _antiforgeryToken?.RequestToken;

    public bool IsExploreLoading { get; private set; }

    public bool IsSearching { get; private set; }

    public bool IsLoadingMoreSearch { get; private set; }

    public bool IsLoadingMoreLiked { get; private set; }

    public string? Error { get; private set; }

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

    public string FeaturedLabel { get; private set; } = "For you";

    public string Greeting => _timeProvider.GetLocalNow().Hour switch
    {
        < 12 => "Good morning",
        < 18 => "Good afternoon",
        _ => "Good evening"
    };

    public string HeaderMessage => !IsGoogleAuthConfigured
        ? "Search YouTube Music below. Google sign-in is not configured on this server."
        : NeedsSignIn
            ? "Sign in with Google to unlock your likes and personalized picks."
            : NeedsYoutubeConnection
                ? "Connect your YouTube Music account to load your likes and personalized picks."
                : "Your likes and picks based on the artists you keep coming back to.";

    public string ConnectButtonLabel => NeedsSignIn
        ? "Sign in with Google"
        : "Connect YouTube Music";

    public string LibrarySummary => NeedsSignIn
        ? "Sign in required"
        : NeedsYoutubeConnection
            ? "Not connected"
            : _likedTracks.Count == 1 ? "1 liked track" : $"{_likedTracks.Count} liked tracks";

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
            Error = reason?.ToLowerInvariant() switch
            {
                OAuthCallbackFeedback.ReasonDenied => "YouTube Music authorization was cancelled.",
                OAuthCallbackFeedback.ReasonSignIn => "Sign in with Google before connecting YouTube Music.",
                OAuthCallbackFeedback.ReasonState => "The authorization session expired or was invalid. Please try again.",
                OAuthCallbackFeedback.ReasonConfig => "Google OAuth is not configured on this server.",
                _ => "Could not complete YouTube Music authorization. Please try again."
            };
        }
    }

    public async Task InitializeAsync(string? auth = null, string? reason = null)
    {
        IsExploreLoading = true;
        Error = null;
        StatusMessage = null;
        NeedsSignIn = false;
        NeedsYoutubeConnection = false;
        HeroTrack = null;
        _quickPicks.Clear();
        _shelves.Clear();
        _recommendationShelves.Clear();
        _likedTracks.Clear();
        _likedTrackIds.Clear();
        _attemptedEnrichmentIds.Clear();

        ApplyAuthFeedback(auth, reason);

        try
        {
            if (!_userContext.IsAuthenticated || string.IsNullOrWhiteSpace(_userContext.UserId))
            {
                NeedsSignIn = true;
                NeedsYoutubeConnection = true;
                return;
            }

            try
            {
                await LoadLikedTracksAsync(_userContext.UserId);
            }
            catch (UnauthorizedAccessException)
            {
                NeedsYoutubeConnection = true;
            }
            catch (Exception ex)
            {
                NeedsYoutubeConnection = IsAuthorizationError(ex);
                var message = UiErrorFormatting.WithCorrelationId(
                    "Could not load your liked tracks. Please try again.",
                    out var correlationId);
                _logger.LogWarning(ex, "Could not load liked tracks from YouTube Music (ref: {CorrelationId}).", correlationId);
                Error = CombineErrors(Error, message);
            }

            var recommendations = await BuildRecommendationShelvesAsync();
            BuildExplore(recommendations);
        }
        catch (Exception ex)
        {
            var message = UiErrorFormatting.WithCorrelationId(
                "Could not load YouTube Music. Please try again.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not initialize YouTube Music explore page (ref: {CorrelationId}).", correlationId);
            Error = CombineErrors(Error, message);
        }
        finally
        {
            IsExploreLoading = false;
        }
    }

    public Task AuthorizeAsync() => _musicService.AuthorizeAsync();

    public async Task SearchAsync()
    {
        var query = SearchQuery.Trim();

        if (string.IsNullOrWhiteSpace(query))
        {
            ClearSearch();
            return;
        }

        SearchQuery = query;
        _lastSearchQuery = query;
        _searchPageToken = null;
        _searchResults.Clear();
        SearchError = null;

        CancelActiveSearch();
        var cancellation = new CancellationTokenSource();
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
            // A newer search replaced this one.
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
                    "Search failed. Please try again.",
                    out var correlationId);
                _logger.LogWarning(ex, "YouTube Music search failed for '{Query}' (ref: {CorrelationId}).", query, correlationId);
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
        SearchQuery = genre;
        return SearchAsync();
    }

    public async Task LoadMoreSearchResultsAsync()
    {
        if (IsLoadingMoreSearch
            || string.IsNullOrEmpty(_searchPageToken)
            || string.IsNullOrWhiteSpace(_lastSearchQuery))
        {
            return;
        }

        var cancellation = _searchCancellation;
        var token = cancellation?.Token ?? CancellationToken.None;
        var query = _lastSearchQuery;

        IsLoadingMoreSearch = true;
        SearchError = null;

        try
        {
            _rateLimiter.EnsureAllowed(RateLimitedAction.Search, _userContext.Current);
            var (tracks, nextPageToken) = await _musicService.SearchTracksAsync(
                query,
                SearchPageSize,
                _searchPageToken,
                token);

            if (token.IsCancellationRequested || !ReferenceEquals(_searchCancellation, cancellation))
            {
                return;
            }

            var existingIds = _searchResults
                .Select(track => track.Id)
                .ToHashSet(StringComparer.Ordinal);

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
            // A new search replaced the current result set.
        }
        catch (UserFacingException ex)
        {
            SearchError = ex.UserMessage;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_searchCancellation, cancellation))
            {
                SearchError = UiErrorFormatting.WithCorrelationId(
                    "Could not load more results. Please try again.",
                    out var correlationId);
                _logger.LogWarning(ex, "Could not load more search results for '{Query}' (ref: {CorrelationId}).", query, correlationId);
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
            || NeedsAuthorization
            || !_userContext.IsAuthenticated
            || string.IsNullOrWhiteSpace(_userContext.UserId)
            || string.IsNullOrEmpty(_nextPageTokenService.NextPageToken))
        {
            return;
        }

        IsLoadingMoreLiked = true;
        Error = null;

        try
        {
            var (tracks, nextPageToken) = await FetchLikedTracksPageAsync(LikedBatchSize);

            foreach (var track in tracks)
            {
                AddLikedTrack(track);
            }

            // Always update the page token so reaching the final page clears CanLoadMore.
            _nextPageTokenService.NextPageToken = string.IsNullOrWhiteSpace(nextPageToken)
                ? null
                : nextPageToken;

            await EnrichLikedTracksAsync();
            await SaveLikedTracksAsync(_userContext.UserId);

            UpdateLikesShelfInPlace();
        }
        catch (UnauthorizedAccessException)
        {
            NeedsYoutubeConnection = true;
        }
        catch (Exception ex)
        {
            NeedsYoutubeConnection = IsAuthorizationError(ex);
            Error = UiErrorFormatting.WithCorrelationId(
                "Could not load more liked tracks. Please try again.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not load more liked tracks (ref: {CorrelationId}).", correlationId);
        }
        finally
        {
            IsLoadingMoreLiked = false;
        }
    }

    public void Dispose() => CancelActiveSearch();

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
        finally
        {
            previous.Dispose();
        }
    }

    private async Task LoadLikedTracksAsync(string userId)
    {
        var (accessToken, refreshToken, _) = await _tokenStorage.GetTokensAsync(userId);

        if (string.IsNullOrEmpty(accessToken) && string.IsNullOrEmpty(refreshToken))
        {
            NeedsYoutubeConnection = true;
            return;
        }

        var saved = await _tracksStore.LoadAsync(userId);

        foreach (var track in saved.Tracks)
        {
            if (string.Equals(track.CategoryId, MusicCategoryId, StringComparison.Ordinal))
            {
                AddLikedTrack(track);
            }
        }

        _nextPageTokenService.NextPageToken = saved.NextPageToken;

        var needsSave = false;

        if (_likedTracks.Count < LikedBatchSize)
        {
            var (tracks, nextPageToken) = await FetchLikedTracksPageAsync(LikedBatchSize - _likedTracks.Count);

            foreach (var track in tracks)
            {
                AddLikedTrack(track);
            }

            _nextPageTokenService.NextPageToken = string.IsNullOrWhiteSpace(nextPageToken)
                ? null
                : nextPageToken;

            if (tracks.Count > 0 || !string.Equals(saved.NextPageToken, _nextPageTokenService.NextPageToken, StringComparison.Ordinal))
            {
                needsSave = true;
            }
        }

        var enriched = await EnrichLikedTracksAsync();
        if (needsSave || enriched)
        {
            await SaveLikedTracksAsync(userId);
        }
    }

    private Task<(IReadOnlyList<YoutubeTrack> Tracks, string? NextPageToken)> FetchLikedTracksPageAsync(int maxResults) =>
        _musicService.GetLikedTracksAsync(_nextPageTokenService.NextPageToken, maxResults);

    private async Task<bool> EnrichLikedTracksAsync()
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
                missingDetails.Select(track => track.Id));

            foreach (var track in missingDetails)
            {
                _attemptedEnrichmentIds.Add(track.Id);
            }

            if (details.Count == 0)
            {
                return false;
            }

            var byId = details.ToDictionary(track => track.Id, StringComparer.Ordinal);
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
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not enrich liked tracks metadata.");
            return false;
        }
    }

    private async Task<List<YoutubeMusicShelf>> BuildRecommendationShelvesAsync()
    {
        var seeds = _likedTracks
            .Where(track => !string.IsNullOrWhiteSpace(track.ChannelId))
            .GroupBy(track => track.ChannelId!, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.First().ChannelTitle, StringComparer.OrdinalIgnoreCase)
            .Take(MaxRecommendationShelves)
            .Select(group => new
            {
                ChannelId = group.Key,
                ChannelTitle = group.First().ChannelTitle
            })
            .ToList();

        if (seeds.Count == 0)
        {
            return [];
        }

        var tasks = seeds
            .Select(seed => BuildRecommendationShelfAsync(seed.ChannelId, seed.ChannelTitle))
            .ToList();

        var shelves = await Task.WhenAll(tasks);

        return shelves
            .Where(shelf => shelf is not null)
            .Cast<YoutubeMusicShelf>()
            .ToList();
    }

    private async Task<YoutubeMusicShelf?> BuildRecommendationShelfAsync(
        string channelId,
        string channelTitle)
    {
        try
        {
            var tracks = await _musicService.GetChannelTracksAsync(channelId, RecommendationCount);

            var recommendations = tracks
                .Where(track => !_likedTrackIds.Contains(track.Id))
                .GroupBy(track => track.Id, StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(RecommendationCount)
                .ToList();

            if (recommendations.Count < 4)
            {
                return null;
            }

            return new YoutubeMusicShelf
            {
                Key = $"because-{channelId}",
                Kicker = "Made for you",
                Title = $"Because you liked {channelTitle}",
                Subtitle = $"More from {channelTitle} and similar picks",
                Tracks = recommendations
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not build recommendations for channel '{ChannelId}'.", channelId);
            return null;
        }
    }

    private void BuildExplore(IReadOnlyList<YoutubeMusicShelf> recommendations)
    {
        _recommendationShelves.Clear();
        _recommendationShelves.AddRange(recommendations);

        HeroTrack = _recommendationShelves
            .SelectMany(shelf => shelf.Tracks)
            .FirstOrDefault()
            ?? _likedTracks.FirstOrDefault();

        FeaturedLabel = "For you";

        _quickPicks.Clear();
        _quickPicks.AddRange(BuildQuickPicks());

        _shelves.Clear();

        if (_likedTracks.Count > 0)
        {
            _shelves.Add(CreateLikesShelf());
        }

        _shelves.AddRange(_recommendationShelves);
    }

    private void UpdateLikesShelfInPlace()
    {
        var likesIndex = _shelves.FindIndex(shelf =>
            string.Equals(shelf.Key, LikesShelfKey, StringComparison.Ordinal));

        if (_likedTracks.Count > 0)
        {
            var likesShelf = CreateLikesShelf();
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

        if (_quickPicks.Count < QuickPickCount)
        {
            _quickPicks.Clear();
            _quickPicks.AddRange(BuildQuickPicks());
        }
    }

    private YoutubeMusicShelf CreateLikesShelf() => new()
    {
        Key = LikesShelfKey,
        Kicker = "Your library",
        Title = "Your likes",
        Subtitle = _likedTracks.Count == 1
            ? "1 track you liked on YouTube Music"
            : $"{_likedTracks.Count} tracks you liked on YouTube Music",
        Tracks = [.. _likedTracks],
        CanLoadMore = !string.IsNullOrEmpty(_nextPageTokenService.NextPageToken)
    };

    private List<YoutubeTrack> BuildQuickPicks()
    {
        var picks = new List<YoutubeTrack>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        AddPicks(_likedTracks, 3);

        foreach (var shelf in _recommendationShelves)
        {
            AddPicks(shelf.Tracks, 2);
        }

        AddPicks(_likedTracks, QuickPickCount);

        foreach (var shelf in _recommendationShelves)
        {
            AddPicks(shelf.Tracks, QuickPickCount);
        }

        return picks;

        void AddPicks(IEnumerable<YoutubeTrack> source, int count)
        {
            var added = 0;

            foreach (var track in source)
            {
                if (added >= count || picks.Count >= QuickPickCount)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(track.Id) && seen.Add(track.Id))
                {
                    picks.Add(track);
                    added++;
                }
            }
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

    private Task SaveLikedTracksAsync(string userId) =>
        _tracksStore.SaveAsync(userId, new SavedYoutubeTracks
        {
            NextPageToken = _nextPageTokenService.NextPageToken,
            Tracks = [.. _likedTracks]
        });

    private static bool IsAuthorizationError(Exception exception) =>
        exception is UnauthorizedAccessException
        || exception.Message.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase)
        || exception.Message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase);

    private static string? CombineErrors(params string?[] errors)
    {
        var messages = errors
            .Where(error => !string.IsNullOrWhiteSpace(error))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return messages.Count == 0 ? null : string.Join(" ", messages);
    }
}

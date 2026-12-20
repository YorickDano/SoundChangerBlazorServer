using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.Options;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

public enum StudioOperation
{
    None,
    Uploading,
    SearchingYoutube,
    LoadingYoutubeTrack,
    ApplyingEffects
}

public enum YoutubeSearchKind
{
    Video,
    Playlist
}

/// <summary>
/// State and commands for the Studio page. Holds per-tab track selection so
/// opening or editing tracks in another tab never mutates this view.
/// </summary>
public sealed class StudioViewModel : IDisposable
{
    private readonly IAudioService _audioService;
    private readonly AudioUploadService _audioUploadService;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly NavigationManager _navigationManager;
    private readonly IJSRuntime? _jsRuntime;
    private readonly ILogger<StudioViewModel> _logger;
    private readonly ActionRateLimiter _rateLimiter;
    private readonly IUserContext _userContext;
    private readonly AudioLimitsOptions _limits;
    private readonly AccessOptions _accessOptions;
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _disposedToken;

    private string? _youtubeSearchQuery;
    private bool _disposed;

    public StudioViewModel(
        IAudioService audioService,
        AudioUploadService audioUploadService,
        IYoutubeDownloader youtubeDownloader,
        NavigationManager navigationManager,
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        AudioLimitsOptions? limits = null,
        ILogger<StudioViewModel>? logger = null,
        IOptions<AccessOptions>? accessOptions = null,
        IJSRuntime? jsRuntime = null)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _audioUploadService = audioUploadService ?? throw new ArgumentNullException(nameof(audioUploadService));
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _limits = limits ?? new AudioLimitsOptions();
        _logger = logger ?? NullLogger<StudioViewModel>.Instance;
        _accessOptions = accessOptions?.Value ?? new AccessOptions();
        _jsRuntime = jsRuntime;
        _disposedToken = _cts.Token;

        _audioService.LibraryChanged += HandleLibraryChanged;
    }

    public event Action? StateChanged;

    public AudioFile? CurrentTrack { get; private set; }

    public IReadOnlyList<AudioFile> SessionTracks { get; private set; } = [];

    public IReadOnlyList<YoutubeVideo>? YoutubeSearchResults { get; private set; }

    public AudioEffectsSettings Settings { get; private set; } = AudioEffectsSettings.Default;

    public AudioOutputFormat OutputFormat
    {
        get => Settings.OutputFormat;
        set => Settings = Settings with { OutputFormat = value };
    }

    public int Mp3BitrateKbps
    {
        get => Settings.Mp3BitrateKbps;
        set => Settings = Settings with { Mp3BitrateKbps = AudioRanges.ClampMp3Bitrate(value) };
    }

    public StudioOperation ActiveOperation { get; private set; } = StudioOperation.None;

    public bool IsBusy => ActiveOperation != StudioOperation.None;

    public bool ShowAudioWorkingOverlay =>
        ActiveOperation is StudioOperation.Uploading
            or StudioOperation.LoadingYoutubeTrack
            or StudioOperation.ApplyingEffects;

    public bool IsLivePreviewEnabled { get; private set; }

    public bool AreSearchResultsVisible { get; private set; }

    public bool IsVersionHistoryVisible { get; private set; }

    public bool PendingScrollToEditor { get; private set; }

    public string? UploadError { get; private set; }

    public string? YoutubeSearchError { get; private set; }

    public string? EffectsError { get; private set; }

    public string? LibraryError { get; private set; }

    public string? DownloadError { get; private set; }

    public bool IsDownloading { get; private set; }

    public string? YoutubeSearchQuery
    {
        get => _youtubeSearchQuery;
        set
        {
            _youtubeSearchQuery = value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                YoutubeSearchError = null;
            }
        }
    }

    public YoutubeSearchKind YoutubeSearchKind { get; set; } = YoutubeSearchKind.Video;

    public bool HasCompletedYoutubeSearch => YoutubeSearchResults is not null;

    public bool HasCurrentTrack => CurrentTrack is not null;

    public bool HasVersionHistory => SessionTracks.Count > 0;

    public bool CanRevertToPreviousVersion => GetCurrentTrackIndex() > 0;

    public bool ShowMp3Bitrate => Settings.OutputFormat == AudioOutputFormat.Mp3;

    public double MaxUploadMegabytes => _limits.MaxUploadMegabytes;

    public double MinTempo => AudioRanges.MinTempo;

    public double MaxTempo => AudioRanges.MaxTempo;

    public double MinPitch => AudioRanges.MinPitch;

    public double MaxPitch => AudioRanges.MaxPitch;

    public double MinVolume => AudioRanges.MinVolume;

    public double MaxVolume => AudioRanges.MaxVolume;

    public double MinBassGainDb => AudioRanges.MinBassGainDb;

    public double MaxBassGainDb => AudioRanges.MaxBassGainDb;

    public double MinQuality => AudioRanges.MinQuality;

    public double MaxQuality => AudioRanges.MaxQuality;

    public double MinLivePreviewTempo => AudioRanges.MinLivePreviewFactor;

    public double MinLivePreviewPitch => AudioRanges.MinLivePreviewFactor;

    public bool ShowTempoPreviewClampHint => IsLivePreviewEnabled && Settings.Tempo < MinLivePreviewTempo;

    public bool ShowPitchPreviewClampHint => IsLivePreviewEnabled && Settings.Pitch < MinLivePreviewPitch;

    public bool IsCurrentTrack(int id) => CurrentTrack is not null && CurrentTrack.Id == id;

    public bool ConsumePendingScrollToEditor()
    {
        if (!PendingScrollToEditor || !HasCurrentTrack)
        {
            return false;
        }

        PendingScrollToEditor = false;
        return true;
    }

    public async Task InitializeAsync(string? videoId, int? trackId = null)
    {
        if (_disposed)
        {
            return;
        }

        RefreshLibrary();

        if (trackId is > 0)
        {
            var requested = SessionTracks.FirstOrDefault(file => file.Id == trackId.Value);
            if (requested is not null)
            {
                CurrentTrack = requested;
                PendingScrollToEditor = true;
            }

            if (!_disposedToken.IsCancellationRequested)
            {
                _navigationManager.NavigateTo("/", forceLoad: false);
            }

            return;
        }

        if (!YoutubeIds.IsValidVideoId(videoId))
        {
            return;
        }

        var existing = SessionTracks.FirstOrDefault(file => file.VideoId == videoId && !file.IsProcessed);

        if (existing is not null)
        {
            YoutubeSearchError = null;
            CurrentTrack = existing;
            PendingScrollToEditor = true;
        }
        else
        {
            await LoadYoutubeTrackAsync(videoId!);
        }

        if (_disposedToken.IsCancellationRequested)
        {
            return;
        }

        _navigationManager.NavigateTo("/", forceLoad: false);
    }

    public Task HandleFileSelectionAsync(InputFileChangeEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (e.FileCount == 0)
        {
            return Task.CompletedTask;
        }

        if (e.FileCount > 1)
        {
            UploadError = "Please upload one audio file at a time.";
            return Task.CompletedTask;
        }

        return UploadFileAsync(e.File);
    }

    public async Task UploadFileAsync(IBrowserFile file)
    {
        ArgumentNullException.ThrowIfNull(file);

        if (IsBusy || _disposed)
        {
            return;
        }

        UploadError = null;
        ActiveOperation = StudioOperation.Uploading;

        try
        {
            EnsureAllowed(RateLimitedAction.Upload);
            var audioFile = await _audioUploadService.SaveUploadAsync(file, _disposedToken);
            CurrentTrack = audioFile;
            PendingScrollToEditor = true;
        }
        catch (OperationCanceledException) when (_disposedToken.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            UploadError = ex.Message;
        }
        catch (IOException ex)
        {
            UploadError = UiErrorFormatting.WithCorrelationId(
                "Could not read the selected file. Make sure it is within the size limit and accessible.",
                out var correlationId);
            _logger.LogWarning(ex, "Upload failed ({FileSummary}, ref: {CorrelationId}).", LogRedaction.Summarize(file.Name), correlationId);
        }
        catch (Exception ex)
        {
            UploadError = UiErrorFormatting.WithCorrelationId(
                "Could not open the selected file. Please choose a valid audio file.",
                out var correlationId);
            _logger.LogWarning(ex, "Failed to upload or convert file ({FileSummary}, ref: {CorrelationId}).", LogRedaction.Summarize(file.Name), correlationId);
        }
        finally
        {
            ActiveOperation = StudioOperation.None;
            RefreshLibrary();
        }
    }

    public async Task SearchYoutubeAsync()
    {
        if (IsBusy || _disposed)
        {
            return;
        }

        YoutubeSearchError = null;

        if (string.IsNullOrWhiteSpace(YoutubeSearchQuery))
        {
            YoutubeSearchError = "Enter a song title, URL, or playlist to search.";
            return;
        }

        var trimmedQuery = YoutubeSearchQuery.Trim();
        var directVideoId = string.Empty;
        var isDirectVideoUrl = YoutubeSearchKind == YoutubeSearchKind.Video
            && YoutubeIds.TryParseVideoId(trimmedQuery, out directVideoId);
        var isDirectPlaylistUrl = YoutubeSearchKind == YoutubeSearchKind.Playlist
            && YoutubeIds.TryParsePlaylistId(trimmedQuery, out _);

        if (!isDirectVideoUrl && !isDirectPlaylistUrl)
        {
            try
            {
                YoutubeApiOptions.EnsureValidSearchQueryLength(trimmedQuery);
            }
            catch (UserFacingException ex)
            {
                YoutubeSearchError = ex.Message;
                return;
            }
        }

        ActiveOperation = StudioOperation.SearchingYoutube;

        try
        {
            EnsureAllowed(RateLimitedAction.Search);
            if (isDirectVideoUrl)
            {
                var video = await _youtubeDownloader.GetVideoAsync(directVideoId!, _disposedToken);
                YoutubeSearchResults = video is not null ? [video] : [];
            }
            else
            {
                YoutubeSearchResults = YoutubeSearchKind == YoutubeSearchKind.Video
                    ? await _youtubeDownloader.SearchVideosAsync(trimmedQuery, _disposedToken)
                    : (await _youtubeDownloader.GetPlaylistAsync(trimmedQuery, _disposedToken)).Videos;
            }

            AreSearchResultsVisible = true;
        }
        catch (OperationCanceledException) when (_disposedToken.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            YoutubeSearchError = ex.Message;
        }
        catch (Exception ex)
        {
            YoutubeSearchError = UiErrorFormatting.WithCorrelationId(
                "YouTube search failed. Please try again.",
                out var correlationId);
            _logger.LogWarning(ex, "YouTube search failed ({QuerySummary}, ref: {CorrelationId}).", LogRedaction.Summarize(YoutubeSearchQuery), correlationId);
        }
        finally
        {
            ActiveOperation = StudioOperation.None;
        }
    }

    public async Task LoadYoutubeTrackAsync(string videoId)
    {
        if (IsBusy || _disposed)
        {
            return;
        }

        YoutubeSearchError = null;
        ActiveOperation = StudioOperation.LoadingYoutubeTrack;

        try
        {
            if (!_audioService.HasLoadedVideo(videoId))
            {
                EnsureSignedInForDownloadsIfRequired();
                EnsureAllowed(RateLimitedAction.Download);
            }

            var loaded = await _audioService.LoadYoutubeVideoAsync(videoId, _disposedToken);

            if (loaded is not null)
            {
                CurrentTrack = loaded;
                PendingScrollToEditor = true;
            }
            else
            {
                YoutubeSearchError = "Could not download this track. It may be unavailable or blocked by YouTube.";
            }
        }
        catch (OperationCanceledException) when (_disposedToken.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            YoutubeSearchError = ex.Message;
        }
        catch (Exception ex)
        {
            YoutubeSearchError = UiErrorFormatting.WithCorrelationId(
                "Could not load this YouTube track.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not load YouTube track '{VideoId}' (ref: {CorrelationId}).", videoId, correlationId);
        }
        finally
        {
            ActiveOperation = StudioOperation.None;
            RefreshLibrary();
        }
    }

    public void OpenTrackVersion(int trackId)
    {
        LibraryError = null;

        var target = _audioService.TryGetById(trackId);
        if (target is null)
        {
            LibraryError = "Could not switch to the selected version.";
        }
        else
        {
            CurrentTrack = target;
            PendingScrollToEditor = true;
        }

        RefreshLibrary();
    }

    public void RevertToPreviousVersion()
    {
        EffectsError = null;
        RefreshLibrary();

        var index = GetCurrentTrackIndex();
        if (index > 0)
        {
            CurrentTrack = SessionTracks[index - 1];
        }
    }

    public async Task ApplyEffectsAsync()
    {
        if (IsBusy || _disposed || CurrentTrack is null)
        {
            return;
        }

        EffectsError = null;
        ActiveOperation = StudioOperation.ApplyingEffects;

        try
        {
            EnsureSignedInForDownloadsIfRequired();
            EnsureAllowed(RateLimitedAction.Process);
            var snapshot = Settings.Normalized();
            var rendered = await _audioService.ApplyEffectsAsync(CurrentTrack.Id, snapshot, _disposedToken);
            CurrentTrack = rendered;
            // Reset live preview sliders back to neutral so the newly rendered
            // track is not double-processed when played immediately.
            Settings = Settings.WithResetEffects();
        }
        catch (OperationCanceledException) when (_disposedToken.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            EffectsError = ex.Message;
        }
        catch (Exception ex)
        {
            EffectsError = UiErrorFormatting.WithCorrelationId(
                "Could not process the audio file. Please try again.",
                out var correlationId);
            _logger.LogWarning(ex, "Audio processing failed (ref: {CorrelationId}).", correlationId);
        }
        finally
        {
            ActiveOperation = StudioOperation.None;
            RefreshLibrary();
        }
    }

    public void DeleteTrackVersion(int trackId)
    {
        LibraryError = null;

        try
        {
            _audioService.DeleteTrack(trackId);
        }
        catch (UserFacingException ex)
        {
            LibraryError = ex.Message;
        }
        catch (Exception ex)
        {
            LibraryError = UiErrorFormatting.WithCorrelationId(
                "Could not delete the selected version.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not delete audio id {AudioId} (ref: {CorrelationId}).", trackId, correlationId);
        }

        RefreshLibrary();
    }

    public void ResetEffects() => Settings = Settings.WithResetEffects();

    public void ToggleLivePreview() => IsLivePreviewEnabled = !IsLivePreviewEnabled;

    public void SetTempo(double? value)
    {
        if (value is { } tempo && double.IsFinite(tempo))
        {
            Settings = Settings with { Tempo = tempo };
        }
    }

    public void SetPitch(double? value)
    {
        if (value is { } pitch && double.IsFinite(pitch))
        {
            Settings = Settings with { Pitch = pitch };
        }
    }

    public void SetVolume(double? value)
    {
        if (value is { } volume && double.IsFinite(volume))
        {
            Settings = Settings with { Volume = volume };
        }
    }

    public void SetBassGainDb(double? value)
    {
        if (value is { } bassGainDb && double.IsFinite(bassGainDb))
        {
            Settings = Settings with { BassGainDb = bassGainDb };
        }
    }

    public void SetQuality(double? value)
    {
        if (value is { } quality && double.IsFinite(quality))
        {
            Settings = Settings with { Quality = quality };
        }
    }

    public void SetOutputFormat(AudioOutputFormat format) =>
        Settings = Settings with { OutputFormat = format };

    public void SetMp3BitrateKbps(int bitrateKbps) =>
        Settings = Settings with { Mp3BitrateKbps = AudioRanges.ClampMp3Bitrate(bitrateKbps) };

    public void DismissUploadError() => UploadError = null;

    public void DismissYoutubeSearchError() => YoutubeSearchError = null;

    public void DismissEffectsError() => EffectsError = null;

    public void DismissLibraryError() => LibraryError = null;

    public void ToggleSearchResults() => AreSearchResultsVisible = !AreSearchResultsVisible;

    public void ToggleVersionHistory() => IsVersionHistoryVisible = !IsVersionHistoryVisible;

    public void ClearDownloadError() => DownloadError = null;

    public async Task DownloadTrackAsync(int? sourceId = null)
    {
        if (IsDownloading || _disposed)
        {
            return;
        }

        var targetId = sourceId is > 0
            ? sourceId.Value
            : CurrentTrack?.Id ?? _audioService.GetTracks().LastOrDefault()?.Id ?? 0;

        if (targetId <= 0)
        {
            return;
        }

        IsDownloading = true;
        DownloadError = null;

        try
        {
            EnsureSignedInForDownloadsIfRequired();

            if (_audioService.NeedsMp3Conversion(targetId))
            {
                EnsureAllowed(RateLimitedAction.Process);
            }

            var mp3File = await _audioService.ConvertToMp3Async(targetId, _disposedToken);

            if (_jsRuntime is not null && !_disposedToken.IsCancellationRequested)
            {
                await _jsRuntime.TryTriggerDownloadAsync(mp3File, _disposedToken);
            }
        }
        catch (OperationCanceledException) when (_disposedToken.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            DownloadError = ex.Message;
        }
        catch (Exception ex)
        {
            DownloadError = UiErrorFormatting.WithCorrelationId(
                "Could not prepare the MP3 download.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not prepare track download (ref: {CorrelationId}).", correlationId);
        }
        finally
        {
            IsDownloading = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _audioService.LibraryChanged -= HandleLibraryChanged;
        _cts.Cancel();
        _cts.Dispose();
    }

    public void SyncFromLibrary()
    {
        if (_disposed)
        {
            return;
        }

        RefreshLibrary();
    }

    private void HandleLibraryChanged()
    {
        if (_disposed)
        {
            return;
        }

        StateChanged?.Invoke();
    }

    private int GetCurrentTrackIndex()
    {
        if (CurrentTrack is null)
        {
            return -1;
        }

        for (var i = 0; i < SessionTracks.Count; i++)
        {
            if (SessionTracks[i].Id == CurrentTrack.Id)
            {
                return i;
            }
        }

        return -1;
    }

    private void EnsureAllowed(RateLimitedAction action) =>
        _rateLimiter.EnsureAllowed(action, _userContext.Current);

    private void EnsureSignedInForDownloadsIfRequired() =>
        _accessOptions.EnsureDownloadAllowed(_userContext.Current);

    private void RefreshLibrary()
    {
        var tracks = _audioService.GetTracks();
        SessionTracks = tracks;

        if (CurrentTrack is not null)
        {
            var refreshed = tracks.FirstOrDefault(t => t.Id == CurrentTrack.Id);
            CurrentTrack = refreshed ?? tracks.LastOrDefault();
        }
        else if (tracks.Count > 0)
        {
            CurrentTrack = tracks[^1];
        }
    }
}

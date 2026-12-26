using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;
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
    ApplyingEffects,
    Downloading
}

public enum YoutubeSearchKind
{
    Video,
    Playlist
}

public enum PitchDisplayMode
{
    Ratio,
    Semitones
}

/// <summary>
/// State and commands for the Studio page. Holds per-tab track selection so
/// opening or editing tracks in another tab never mutates this view.
/// </summary>
public sealed class StudioViewModel : PageViewModel
{
    private readonly IAudioService _audioService;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly NavigationManager _navigationManager;
    private readonly StudioPresetService _presetService;
    private readonly CircuitAntiforgeryToken? _antiforgeryToken;
    private readonly IJSRuntime? _jsRuntime;
    private readonly AudioLimitsOptions _limits;

    private string? _youtubeSearchQuery;
    private string? _newPresetName;
    private bool _presetsLoaded;

    public StudioViewModel(
        IAudioService audioService,
        IYoutubeDownloader youtubeDownloader,
        NavigationManager navigationManager,
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        AudioLimitsOptions? limits = null,
        ILogger<StudioViewModel>? logger = null,
        CircuitAntiforgeryToken? antiforgeryToken = null,
        IJSRuntime? jsRuntime = null,
        StudioPresetService? presetService = null)
        : base(rateLimiter, userContext, logger ?? NullLogger<StudioViewModel>.Instance)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _limits = limits ?? new AudioLimitsOptions();
        _antiforgeryToken = antiforgeryToken;
        _jsRuntime = jsRuntime;
        _presetService = presetService ?? new StudioPresetService(userContext, presetStore: null, jsRuntime);

        _audioService.LibraryChanged += HandleLibraryChanged;
    }

    public event Action? StateChanged;

    public AudioFile? CurrentTrack { get; private set; }

    public IReadOnlyList<AudioFile> SessionTracks { get; private set; } = [];

    public IReadOnlyList<YoutubeVideo>? YoutubeSearchResults { get; private set; }

    public AudioEffectsSettings Settings { get; private set; } = AudioEffectsSettings.Default;

    public PitchDisplayMode PitchMode { get; private set; } = PitchDisplayMode.Ratio;

    public bool IsSemitonePitchMode => PitchMode == PitchDisplayMode.Semitones;

    public double PitchSemitones => AudioRanges.PitchRatioToSemitones(Settings.Pitch);

    public int PitchSemitoneSliderValue =>
        (int)Math.Round(PitchSemitones, MidpointRounding.AwayFromZero);

    public bool IsPitchSnappedToSemitone =>
        Math.Abs(Settings.Pitch - AudioRanges.SemitonesToPitchRatio(PitchSemitoneSliderValue))
        <= AudioPreset.FactorMatchEpsilon;

    public int MinPitchSemitones => AudioRanges.MinPitchSemitones;

    public int MaxPitchSemitones => AudioRanges.MaxPitchSemitones;

    public bool ShowPitchBelowSemitoneRangeHint =>
        IsSemitonePitchMode && Settings.Pitch < AudioRanges.SemitonesToPitchRatio(MinPitchSemitones) - AudioRanges.NeutralEpsilon;

    public IReadOnlyList<AudioPreset> BuiltInPresets => BuiltInAudioPresets.All;

    public IReadOnlyList<AudioPreset> UserPresets { get; private set; } = [];

    public bool IsPresetStorageSynced => _presetService.IsSyncedToAccount;

    public bool IsPresetSaveFormOpen { get; private set; }

    public bool IsPresetBusy { get; private set; }

    public string? PresetError { get; private set; }

    public string? NewPresetName
    {
        get => _newPresetName;
        set
        {
            _newPresetName = value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                PresetError = null;
            }
        }
    }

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

    public bool ShowAudioWorkingOverlay =>
        ActiveOperation is StudioOperation.Uploading
            or StudioOperation.LoadingYoutubeTrack
            or StudioOperation.ApplyingEffects;

    public bool IsLivePreviewEnabled { get; private set; }

    public bool AreSearchResultsVisible { get; private set; }

    public bool IsVersionHistoryVisible { get; private set; }

    public string? PendingDeepLinkVideoId { get; private set; }

    public bool PendingScrollToEditor { get; private set; }

    public string? YoutubeSearchError { get; private set; }

    public string? OperationError { get; private set; }

    public bool IsDownloading => ActiveOperation == StudioOperation.Downloading;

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

    public async Task<bool> InitializeAsync(
        string? videoId,
        int? trackId = null,
        bool requireConfirmation = false)
    {
        if (IsDisposed)
        {
            return false;
        }

        RefreshLibrary();

        if (trackId is > 0)
        {
            if (IsBusy)
            {
                return false;
            }

            PendingDeepLinkVideoId = null;
            var requested = SessionTracks.FirstOrDefault(file => file.Id == trackId.Value);
            if (requested is not null)
            {
                CurrentTrack = requested;
                PendingScrollToEditor = true;
            }

            return ReturnToStudio();
        }

        if (!YoutubeIds.IsValidVideoId(videoId))
        {
            PendingDeepLinkVideoId = null;
            return true;
        }

        var existing = SessionTracks.FirstOrDefault(file => file.VideoId == videoId && !file.IsProcessed);

        if (IsBusy)
        {
            OperationError = UserFacingException.WorkspaceBusyMessage;
            return false;
        }

        if (existing is not null)
        {
            PendingDeepLinkVideoId = null;
            OperationError = null;
            CurrentTrack = existing;
            PendingScrollToEditor = true;
        }
        else if (requireConfirmation)
        {
            PendingDeepLinkVideoId = videoId;
            return true;
        }
        else
        {
            PendingDeepLinkVideoId = null;
            await LoadYoutubeTrackAsync(videoId!);
        }

        return ReturnToStudio();
    }

    public async Task ConfirmDeepLinkAsync()
    {
        var videoId = PendingDeepLinkVideoId;
        if (string.IsNullOrWhiteSpace(videoId) || IsBusy || IsDisposed)
        {
            return;
        }

        PendingDeepLinkVideoId = null;
        await LoadYoutubeTrackAsync(videoId);
        ReturnToStudio();
    }

    public void DismissDeepLink()
    {
        PendingDeepLinkVideoId = null;
        ReturnToStudio();
    }

    private bool ReturnToStudio()
    {
        if (DisposedToken.IsCancellationRequested)
        {
            return false;
        }

        _navigationManager.NavigateTo("/", replace: true);
        return true;
    }

    public Task UploadSelectedFileAsync() =>
        RunStudioAsync(
            StudioOperation.Uploading,
            async ct =>
            {
                if (_jsRuntime is null)
                {
                    return;
                }

                var result = await _jsRuntime.TryInvokeAsync<UploadResult?>(
                    "soundChanger.uploadSelectedFile",
                    ct,
                    fallback: null,
                    "studio-file-input",
                    _antiforgeryToken?.RequestToken ?? string.Empty,
                    _limits.MaxUploadBytes);

                if (result is null)
                {
                    if (!ct.IsCancellationRequested && !IsDisposed)
                    {
                        OperationError = "Could not upload the selected file. Please try again.";
                    }

                    return;
                }

                if (string.Equals(result.Status, "empty", StringComparison.Ordinal)
                    || string.Equals(result.Status, "aborted", StringComparison.Ordinal))
                {
                    return;
                }

                if (string.Equals(result.Status, "ok", StringComparison.Ordinal) && result.TrackId is > 0)
                {
                    RefreshLibrary();
                    var uploaded = _audioService.TryGetById(result.TrackId.Value);
                    if (uploaded is not null)
                    {
                        CurrentTrack = uploaded;
                        PendingScrollToEditor = true;
                        return;
                    }
                }

                OperationError = string.IsNullOrWhiteSpace(result.Error)
                    ? "Could not open the selected file. Please choose a valid audio file."
                    : result.Error;
            },
            "Could not open the selected file. Please choose a valid audio file.",
            onFinally: RefreshLibrary);

    public Task SearchYoutubeAsync()
    {
        if (IsBusy || IsDisposed)
        {
            return Task.CompletedTask;
        }

        OperationError = null;
        YoutubeSearchError = null;

        if (string.IsNullOrWhiteSpace(YoutubeSearchQuery))
        {
            YoutubeSearchError = "Enter a song title, URL, or playlist to search.";
            return Task.CompletedTask;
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
                return Task.CompletedTask;
            }
        }

        return RunStudioAsync(
            StudioOperation.SearchingYoutube,
            async ct =>
            {
                if (isDirectVideoUrl)
                {
                    var video = await _youtubeDownloader.GetVideoAsync(directVideoId!, ct);
                    YoutubeSearchResults = video is not null ? [video] : [];
                }
                else
                {
                    YoutubeSearchResults = YoutubeSearchKind == YoutubeSearchKind.Video
                        ? await _youtubeDownloader.SearchVideosAsync(trimmedQuery, ct)
                        : (await _youtubeDownloader.GetPlaylistAsync(trimmedQuery, ct)).Videos;
                }

                AreSearchResultsVisible = true;
            },
            "YouTube search failed. Please try again.",
            rateLimit: RateLimitedAction.Search);
    }

    public Task LoadYoutubeTrackAsync(string videoId) =>
        RunStudioAsync(
            StudioOperation.LoadingYoutubeTrack,
            async ct =>
            {
                if (!_audioService.HasLoadedVideo(videoId))
                {
                    EnsureAllowed(RateLimitedAction.Download);
                }

                var loaded = await _audioService.LoadYoutubeVideoAsync(videoId, ct);

                if (loaded is not null)
                {
                    CurrentTrack = loaded;
                    PendingScrollToEditor = true;
                }
                else
                {
                    OperationError = "Could not download this track. It may be unavailable or blocked by YouTube.";
                }
            },
            "Could not load this YouTube track.",
            onFinally: RefreshLibrary);

    public void OpenTrackVersion(int trackId)
    {
        if (IsBusy || IsDisposed)
        {
            return;
        }

        OperationError = null;

        var target = _audioService.TryGetById(trackId);
        if (target is null)
        {
            OperationError = "Could not switch to the selected version.";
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
        if (IsBusy || IsDisposed)
        {
            return;
        }

        OperationError = null;
        RefreshLibrary();

        var index = GetCurrentTrackIndex();
        if (index > 0)
        {
            CurrentTrack = SessionTracks[index - 1];
        }
    }

    public Task ApplyEffectsAsync()
    {
        if (CurrentTrack is null)
        {
            return Task.CompletedTask;
        }

        var sourceTrackId = CurrentTrack.Id;
        return RunStudioAsync(
            StudioOperation.ApplyingEffects,
            async ct =>
            {
                EnsureAllowed(RateLimitedAction.Process);
                var snapshot = Settings.Normalized();
                var rendered = await _audioService.ApplyEffectsAsync(sourceTrackId, snapshot, ct);
                CurrentTrack = rendered;
                // Reset live preview sliders back to neutral so the newly rendered
                // track is not double-processed when played immediately.
                Settings = Settings.WithResetEffects();
            },
            "Could not process the audio file. Please try again.",
            onFinally: RefreshLibrary);
    }

    public void DeleteTrackVersion(int trackId)
    {
        RunSync(
            () => _audioService.DeleteTrack(trackId),
            error => OperationError = error,
            "Could not delete the selected version.");

        if (!IsBusy && !IsDisposed)
        {
            RefreshLibrary();
        }
    }

    public void ResetEffects() => Settings = Settings.WithResetEffects();

    public void ToggleLivePreview() => IsLivePreviewEnabled = !IsLivePreviewEnabled;

    public void SetPitchMode(PitchDisplayMode mode) => PitchMode = mode;

    public void SetPitchSemitones(double? value)
    {
        if (value is { } semitones && double.IsFinite(semitones))
        {
            Settings = Settings with { Pitch = AudioRanges.SemitonesToPitchRatio(semitones) };
        }
    }

    public bool IsPresetActive(AudioPreset preset) => preset.Matches(Settings);

    public void ApplyPreset(AudioPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (IsBusy || IsDisposed)
        {
            return;
        }

        PresetError = null;
        Settings = preset.ApplyTo(Settings);
    }

    public void OpenSavePresetForm()
    {
        if (IsBusy || IsDisposed)
        {
            return;
        }

        PresetError = null;
        IsPresetSaveFormOpen = true;
    }

    public void CloseSavePresetForm()
    {
        IsPresetSaveFormOpen = false;
        NewPresetName = null;
        PresetError = null;
    }

    public void DismissPresetError() => PresetError = null;

    public async Task<bool> LoadUserPresetsAsync()
    {
        if (_presetsLoaded || IsPresetBusy || IsDisposed)
        {
            return false;
        }

        IsPresetBusy = true;
        try
        {
            var (succeeded, presets) = await _presetService.TryListAsync(DisposedToken);
            if (!succeeded || IsDisposed)
            {
                return false;
            }

            UserPresets = presets;
            _presetsLoaded = true;
            return presets.Count > 0;
        }
        catch (OperationCanceledException) when (DisposedToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not load saved audio presets.");
            return false;
        }
        finally
        {
            IsPresetBusy = false;
        }
    }

    public Task SaveCurrentPresetAsync()
    {
        if (IsBusy || IsPresetBusy || IsDisposed)
        {
            return Task.CompletedTask;
        }

        PresetError = null;

        if (!AudioPreset.TryNormalizeName(NewPresetName, out var normalizedName, out var validationError))
        {
            PresetError = validationError;
            return Task.CompletedTask;
        }

        var snapshot = Settings.Normalized();
        return RunGuardedAsync(
            isBlocked: () => IsBusy || IsPresetBusy,
            setBusy: busy => IsPresetBusy = busy,
            token: DisposedToken,
            body: async ct =>
            {
                var (saved, updatedList) = await _presetService.SaveAsync(normalizedName, snapshot, ct);
                UserPresets = updatedList ?? AudioPreset.Upsert(UserPresets, saved);
                _presetsLoaded = true;
                NewPresetName = null;
                IsPresetSaveFormOpen = false;
            },
            setError: error => PresetError = error,
            fallbackMessage: "Could not save the preset. Please try again.");
    }

    public Task DeleteUserPresetAsync(string presetId)
    {
        if (IsBusy || IsPresetBusy || IsDisposed || string.IsNullOrWhiteSpace(presetId))
        {
            return Task.CompletedTask;
        }

        return RunGuardedAsync(
            isBlocked: () => IsBusy || IsPresetBusy,
            setBusy: busy => IsPresetBusy = busy,
            token: DisposedToken,
            body: async ct =>
            {
                var updatedList = await _presetService.DeleteAsync(presetId, ct);
                UserPresets = updatedList
                    ?? UserPresets.Where(p => !string.Equals(p.Id, presetId, StringComparison.Ordinal)).ToList();
            },
            setError: error => PresetError = error,
            fallbackMessage: "Could not delete the preset. Please try again.");
    }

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

    public void DismissYoutubeSearchError() => YoutubeSearchError = null;

    public void DismissOperationError() => OperationError = null;

    public void ToggleSearchResults() => AreSearchResultsVisible = !AreSearchResultsVisible;

    public void ToggleVersionHistory() => IsVersionHistoryVisible = !IsVersionHistoryVisible;

    public Task DownloadTrackAsync(int? sourceId = null)
    {
        var targetId = sourceId is > 0
            ? sourceId.Value
            : CurrentTrack?.Id ?? _audioService.GetTracks().LastOrDefault()?.Id ?? 0;

        if (targetId <= 0)
        {
            return Task.CompletedTask;
        }

        return RunStudioAsync(
            StudioOperation.Downloading,
            async ct =>
            {
                if (_audioService.NeedsMp3Conversion(targetId))
                {
                    EnsureAllowed(RateLimitedAction.Process);
                }

                var mp3File = await _audioService.ConvertToMp3Async(targetId, ct);

                if (_jsRuntime is not null && !ct.IsCancellationRequested)
                {
                    await _jsRuntime.TryTriggerDownloadAsync(mp3File, ct);
                }
            },
            "Could not prepare the MP3 download.");
    }

    protected override void OnDisposing()
    {
        _audioService.LibraryChanged -= HandleLibraryChanged;
        if (_jsRuntime is not null && ActiveOperation == StudioOperation.Uploading)
        {
            _ = _jsRuntime.TryInvokeVoidAsync("soundChanger.abortUpload");
        }
    }

    internal sealed record UploadResult(string? Status, int? TrackId, string? Error);

    public void SyncFromLibrary()
    {
        if (IsDisposed)
        {
            return;
        }

        RefreshLibrary();
    }

    private void HandleLibraryChanged()
    {
        if (IsDisposed)
        {
            return;
        }

        StateChanged?.Invoke();
    }

    private Task<bool> RunStudioAsync(
        StudioOperation operation,
        Func<CancellationToken, Task> body,
        string fallbackMessage,
        RateLimitedAction? rateLimit = null,
        Action? onFinally = null,
        Func<Exception, bool>? handleException = null,
        [CallerMemberName] string caller = "") =>
        RunGuardedAsync(
            isBlocked: () => IsBusy,
            setBusy: busy =>
            {
                ActiveOperation = busy ? operation : StudioOperation.None;
                IsBusy = busy;
            },
            token: DisposedToken,
            body: body,
            setError: operation == StudioOperation.SearchingYoutube
                ? error => YoutubeSearchError = error
                : error => OperationError = error,
            fallbackMessage: fallbackMessage,
            rateLimit: rateLimit,
            onFinally: onFinally,
            handleException: handleException,
            operation: caller);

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

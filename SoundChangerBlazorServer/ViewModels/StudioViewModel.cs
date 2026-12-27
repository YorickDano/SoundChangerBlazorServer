using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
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
    SearchingYoutube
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
    private readonly IUserWorkspace _workspace;
    private readonly AudioJobQueue _jobQueue;
    private readonly AudioService _audioService;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly NavigationManager _navigationManager;
    private readonly StudioPresetService _presetService;
    private readonly PlayerDockState _playerDock;
    private readonly CircuitAntiforgeryToken _antiforgeryToken;
    private readonly IJSRuntime _jsRuntime;
    private readonly AudioLimitsOptions _limits;
    private readonly Dictionary<Guid, SubmittedStudioJob> _submittedJobs = [];

    private AudioFile? _currentTrack;
    private AudioEffectsSettings _settings = AudioEffectsSettings.Default;
    private bool _isLivePreviewEnabled;
    private bool _suppressDockSync;
    private string? _youtubeSearchQuery;
    private string? _newPresetName;
    private bool _presetsLoaded;

    public StudioViewModel(
        IUserWorkspace workspace,
        AudioJobQueue jobQueue,
        AudioService audioService,
        IYoutubeDownloader youtubeDownloader,
        NavigationManager navigationManager,
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        AudioLimitsOptions limits,
        ILogger<StudioViewModel> logger,
        CircuitAntiforgeryToken antiforgeryToken,
        IJSRuntime jsRuntime,
        StudioPresetService presetService,
        PlayerDockState playerDock)
        : base(rateLimiter, userContext, logger)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(jobQueue);
        ArgumentNullException.ThrowIfNull(audioService);
        ArgumentNullException.ThrowIfNull(youtubeDownloader);
        ArgumentNullException.ThrowIfNull(navigationManager);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(antiforgeryToken);
        ArgumentNullException.ThrowIfNull(jsRuntime);
        ArgumentNullException.ThrowIfNull(presetService);
        ArgumentNullException.ThrowIfNull(playerDock);

        _workspace = workspace;
        _jobQueue = jobQueue;
        _audioService = audioService;
        _youtubeDownloader = youtubeDownloader;
        _navigationManager = navigationManager;
        _limits = limits;
        _antiforgeryToken = antiforgeryToken;
        _jsRuntime = jsRuntime;
        _presetService = presetService;
        _playerDock = playerDock;

        _workspace.Changed += HandleWorkspaceChanged;
        WorkspaceJobs = _workspace.GetJobs();
    }

    public event Action? StateChanged;

    public AudioFile? CurrentTrack
    {
        get => _currentTrack;
        private set
        {
            _currentTrack = value;
            SyncPlayerDock();
        }
    }

    public IReadOnlyList<AudioFile> SessionTracks { get; private set; } = [];

    public IReadOnlyList<YoutubeVideo>? YoutubeSearchResults { get; private set; }

    public AudioEffectsSettings Settings
    {
        get => _settings;
        private set
        {
            _settings = value;
            SyncPlayerDock();
        }
    }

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

    public bool IsUploading => ActiveOperation == StudioOperation.Uploading;

    public IReadOnlyList<AudioJobSnapshot> WorkspaceJobs { get; private set; } = [];

    public IReadOnlyList<AudioJobSnapshot> ActiveEffectsJobs =>
        WorkspaceJobs.Where(static j => j.IsActive && j.Operation == AudioJobOperation.ApplyEffects).ToArray();

    public IReadOnlyList<AudioJobSnapshot> ActiveDownloadJobs =>
        WorkspaceJobs.Where(static j => j.IsActive && j.Operation == AudioJobOperation.YoutubeDownload).ToArray();

    internal AudioJobHandle? LastSubmittedJob { get; private set; }

    public AudioJobSnapshot? TryGetActiveDownloadJob(string videoId) =>
        WorkspaceJobs.FirstOrDefault(j =>
            j.IsActive
            && j.Operation == AudioJobOperation.YoutubeDownload
            && string.Equals(j.SourceVideoId, videoId, StringComparison.Ordinal));

    public bool CancelJob(Guid jobId)
    {
        var cancelled = _workspace.CancelJob(jobId);
        if (cancelled)
        {
            _submittedJobs.Remove(jobId);
            WorkspaceJobs = _workspace.GetJobs();
        }

        return cancelled;
    }

    public bool IsLivePreviewEnabled
    {
        get => _isLivePreviewEnabled;
        private set
        {
            _isLivePreviewEnabled = value;
            SyncPlayerDock();
        }
    }

    public bool AreSearchResultsVisible { get; private set; }

    public bool IsVersionHistoryVisible { get; private set; }

    public string? PendingDeepLinkVideoId { get; private set; }

    public bool PendingScrollToEditor { get; private set; }

    public string? YoutubeSearchError { get; private set; }

    public string? OperationError { get; private set; }

    public bool IsDownloading => _playerDock.IsDownloading;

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

        HydrateFromPlayerDock();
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
                var result = await _jsRuntime.TryInvokeAsync<UploadResult?>(
                    "soundChanger.uploadSelectedFile",
                    ct,
                    fallback: null,
                    "studio-file-input",
                    _antiforgeryToken.RequestToken ?? string.Empty,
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

                OperationError = !string.IsNullOrWhiteSpace(result.Error)
                    ? result.Error
                    : MapUploadErrorCode(result.Code);
            },
            UserFacingException.UnreadableAudio().Message,
            onFinally: RefreshLibrary);

    private string MapUploadErrorCode(string? code) => code switch
    {
        "multiple" => "Please upload one audio file at a time.",
        "empty-file" => UserFacingException.UnreadableAudio().Message,
        "too-large" => UserFacingException.UploadTooLarge(_limits.MaxUploadBytes).Message,
        "network" => "Could not upload the selected file. Please try again.",
        _ => UserFacingException.UnreadableAudio().Message
    };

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

    public Task LoadYoutubeTrackAsync(string videoId, string? title = null)
    {
        if (IsDisposed)
        {
            return Task.CompletedTask;
        }

        OperationError = null;

        if (_audioService.HasLoadedVideo(videoId))
        {
            RefreshLibrary();
            var existing = SessionTracks.FirstOrDefault(f => f.VideoId == videoId && !f.IsProcessed);
            if (existing is not null)
            {
                CurrentTrack = existing;
                PendingScrollToEditor = true;
                return Task.CompletedTask;
            }
        }

        var activeDownload = TryGetActiveDownloadJob(videoId);
        if (activeDownload is not null)
        {
            _submittedJobs[activeDownload.Id] = new SubmittedStudioJob(
                AudioJobOperation.YoutubeDownload,
                CurrentTrack?.Id,
                AutoSelect: true);
            return Task.CompletedTask;
        }

        try
        {
            EnsureAllowed(RateLimitedAction.Download);
            var handle = _jobQueue.EnqueueYoutubeDownload(_workspace, videoId, title);
            LastSubmittedJob = handle;
            _submittedJobs[handle.Id] = new SubmittedStudioJob(
                AudioJobOperation.YoutubeDownload,
                CurrentTrack?.Id,
                AutoSelect: true);
            WorkspaceJobs = _workspace.GetJobs();
        }
        catch (UserFacingException ex)
        {
            OperationError = ex.Message;
        }
        catch (Exception ex)
        {
            OperationError = UiErrorFormatting.WithCorrelationId("Could not load this YouTube track.", out var correlationId);
            Logger.LogWarning(ex, "LoadYoutubeTrackAsync enqueue failed (ref: {CorrelationId}).", correlationId);
        }

        return Task.CompletedTask;
    }

    public void OpenTrackVersion(int trackId)
    {
        if (IsBusy || IsDisposed)
        {
            return;
        }

        OperationError = null;
        SuppressPendingAutoSelect();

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
        SuppressPendingAutoSelect();
        RefreshLibrary();

        var index = GetCurrentTrackIndex();
        if (index > 0)
        {
            CurrentTrack = SessionTracks[index - 1];
        }
    }

    public Task ApplyEffectsAsync()
    {
        if (CurrentTrack is null || IsDisposed)
        {
            return Task.CompletedTask;
        }

        OperationError = null;
        var source = CurrentTrack;

        try
        {
            EnsureAllowed(RateLimitedAction.Process);
            var snapshot = Settings.Normalized();
            var handle = _jobQueue.EnqueueApplyEffects(_workspace, source, snapshot);
            LastSubmittedJob = handle;
            _submittedJobs[handle.Id] = new SubmittedStudioJob(
                AudioJobOperation.ApplyEffects,
                source.Id,
                AutoSelect: true);
            WorkspaceJobs = _workspace.GetJobs();
        }
        catch (UserFacingException ex)
        {
            OperationError = ex.Message;
        }
        catch (Exception ex)
        {
            OperationError = UiErrorFormatting.WithCorrelationId("Could not process the audio file. Please try again.", out var correlationId);
            Logger.LogWarning(ex, "ApplyEffectsAsync enqueue failed (ref: {CorrelationId}).", correlationId);
        }

        return Task.CompletedTask;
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

    public async Task DownloadTrackAsync(int? sourceId = null)
    {
        if (IsDisposed)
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

        OperationError = null;
        var immediateMp3 = await _playerDock.RequestDownloadAsync(_workspace, targetId, DisposedToken);
        if (_playerDock.ErrorMessage is { } error)
        {
            OperationError = error;
            return;
        }

        if (immediateMp3 is not null && !DisposedToken.IsCancellationRequested)
        {
            await _jsRuntime.TryTriggerDownloadAsync(immediateMp3, DisposedToken);
        }

        WorkspaceJobs = _workspace.GetJobs();
    }

    protected override void OnDisposing()
    {
        _workspace.Changed -= HandleWorkspaceChanged;
        _playerDock.OnLeftStudio();
        if (ActiveOperation == StudioOperation.Uploading)
        {
            _ = _jsRuntime.TryInvokeVoidAsync("soundChanger.abortUpload");
        }
    }

    internal sealed record UploadResult(string? Status, int? TrackId, string? Error, string? Code = null);

    private sealed record SubmittedStudioJob(
        AudioJobOperation Operation,
        int? ExpectedCurrentTrackId,
        bool AutoSelect);

    public void SyncFromLibrary()
    {
        if (IsDisposed)
        {
            return;
        }

        RefreshLibrary();
        SyncSubmittedJobs();
    }

    private void HandleWorkspaceChanged()
    {
        if (IsDisposed)
        {
            return;
        }

        StateChanged?.Invoke();
    }

    private void SuppressPendingAutoSelect()
    {
        if (_submittedJobs.Count == 0)
        {
            return;
        }

        foreach (var (id, tracked) in _submittedJobs.ToArray())
        {
            if (tracked.AutoSelect)
            {
                _submittedJobs[id] = tracked with { AutoSelect = false };
            }
        }
    }

    private void SyncSubmittedJobs()
    {
        WorkspaceJobs = _workspace.GetJobs();
        if (_submittedJobs.Count == 0)
        {
            return;
        }

        foreach (var (jobId, tracked) in _submittedJobs.ToArray())
        {
            var job = WorkspaceJobs.FirstOrDefault(j => j.Id == jobId);
            if (job is null)
            {
                _submittedJobs.Remove(jobId);
                continue;
            }

            if (!job.IsTerminal)
            {
                continue;
            }

            _submittedJobs.Remove(jobId);

            if (job.Status == AudioJobStatus.Failed)
            {
                OperationError = job.ErrorMessage ?? "The audio job failed. Please try again.";
                continue;
            }

            if (job.Status != AudioJobStatus.Completed || job.ResultTrackId is not { } resultId)
            {
                continue;
            }

            var resultTrack = _audioService.TryGetById(resultId);
            if (resultTrack is null)
            {
                continue;
            }

            if (tracked.AutoSelect
                && (CurrentTrack is null || tracked.ExpectedCurrentTrackId is null || CurrentTrack.Id == tracked.ExpectedCurrentTrackId))
            {
                CurrentTrack = resultTrack;
                if (tracked.Operation == AudioJobOperation.ApplyEffects)
                {
                    Settings = Settings.WithResetEffects();
                }
                else if (tracked.Operation == AudioJobOperation.YoutubeDownload)
                {
                    PendingScrollToEditor = true;
                }
            }
        }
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
                SyncPlayerDock();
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

    private void HydrateFromPlayerDock()
    {
        if (_currentTrack is not null || _playerDock.Track is not { } dockTrack)
        {
            return;
        }

        var existing = _audioService.TryGetById(dockTrack.Id);
        if (existing is null)
        {
            return;
        }

        _suppressDockSync = true;
        try
        {
            _currentTrack = existing;
            _settings = _playerDock.LiveSettings;
            _isLivePreviewEnabled = _playerDock.LivePreviewEnabled;
        }
        finally
        {
            _suppressDockSync = false;
        }
    }

    private void SyncPlayerDock()
    {
        if (_suppressDockSync || IsDisposed)
        {
            return;
        }

        _playerDock.SyncFromStudio(
            _currentTrack,
            _settings,
            _isLivePreviewEnabled,
            IsBusy,
            IsDownloading);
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

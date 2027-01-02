using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.YouTube;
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
    private readonly IYoutubeCatalog _youtubeCatalog;
    private readonly NavigationManager _navigationManager;
    private readonly StudioPresetService _presetService;
    private readonly PlayerDockState _playerDock;
    private readonly CircuitAntiforgeryToken _antiforgeryToken;
    private readonly IJSRuntime _jsRuntime;
    private readonly AudioLimitsOptions _limits;
    private readonly Dictionary<Guid, SubmittedStudioJob> _submittedJobs = [];
    private readonly BusyGate _presetGate = new();

    private AudioFile? _currentTrack;
    private Guid _uploadId;
    private AudioEffectsSettings _settings = AudioEffectsSettings.Default;
    private bool _isLivePreviewEnabled;
    private bool _isAddTrackExpanded;
    private bool _suppressDockSync;
    private string? _youtubeSearchQuery;
    private string? _newPresetName;
    private bool _presetsLoaded;

    public StudioViewModel(
        IUserWorkspace workspace,
        AudioJobQueue jobQueue,
        AudioService audioService,
        IYoutubeCatalog youtubeCatalog,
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
        ArgumentNullException.ThrowIfNull(youtubeCatalog);
        ArgumentNullException.ThrowIfNull(navigationManager);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(antiforgeryToken);
        ArgumentNullException.ThrowIfNull(jsRuntime);
        ArgumentNullException.ThrowIfNull(presetService);
        ArgumentNullException.ThrowIfNull(playerDock);

        _workspace = workspace;
        _jobQueue = jobQueue;
        _audioService = audioService;
        _youtubeCatalog = youtubeCatalog;
        _navigationManager = navigationManager;
        _limits = limits;
        _antiforgeryToken = antiforgeryToken;
        _jsRuntime = jsRuntime;
        _presetService = presetService;
        _playerDock = playerDock;

        _workspace.Changed += NotifyStateChanged;
        WorkspaceJobs = _workspace.GetJobs();
    }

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

    public IReadOnlyList<YoutubeTrack>? YoutubeSearchResults { get; private set; }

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

    public double VolumeDb => AudioRanges.LinearToVolumeDb(Settings.Volume);

    public int PitchSemitoneSliderValue =>
        (int)Math.Round(PitchSemitones, MidpointRounding.AwayFromZero);

    public bool IsPitchSnappedToSemitone =>
        Math.Abs(Settings.Pitch - AudioRanges.SemitonesToPitchRatio(PitchSemitoneSliderValue))
        <= AudioPreset.FactorMatchEpsilon;

    public bool ShowPitchBelowSemitoneRangeHint =>
        IsSemitonePitchMode && Settings.Pitch < AudioRanges.SemitonesToPitchRatio(AudioRanges.MinPitchSemitones) - AudioRanges.NeutralEpsilon;

    public IReadOnlyList<AudioPreset> BuiltInPresets => BuiltInAudioPresets.All;

    public IReadOnlyList<AudioPreset> UserPresets { get; private set; } = [];

    public bool IsPresetStorageSynced => _presetService.IsSyncedToAccount;

    public bool IsPresetSaveFormOpen { get; private set; }

    public bool IsPresetBusy => _presetGate.IsBusy;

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
        set => Settings = Settings with
        {
            OutputFormat = value,
            Mp3BitrateKbps = AudioRanges.ClampExportBitrate(value, Settings.Mp3BitrateKbps)
        };
    }

    public int Mp3BitrateKbps
    {
        get => Settings.Mp3BitrateKbps;
        set => Settings = Settings with { Mp3BitrateKbps = AudioRanges.ClampExportBitrate(OutputFormat, value) };
    }

    public StudioOperation ActiveOperation => Gate.Operation switch
    {
        nameof(UploadSelectedFileAsync) => StudioOperation.Uploading,
        nameof(SearchYoutubeAsync) => StudioOperation.SearchingYoutube,
        _ => StudioOperation.None
    };

    public bool IsUploading => ActiveOperation == StudioOperation.Uploading;

    public bool IsWaitingForUploadProcessing => IsUploading && _workspace.IsUploadWaiting(_uploadId);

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

    public bool ShowOnboardingHero => !HasCurrentTrack;

    public bool CanCollapseAddTrack => HasCurrentTrack;

    public bool IsAddTrackExpanded => !HasCurrentTrack || _isAddTrackExpanded;

    public bool HasVersionHistory => SessionTracks.Count > 0;

    public bool CanRevertToPreviousVersion => GetCurrentTrackIndex() > 0;

    public bool ShowBitrate => Settings.OutputFormat.IsLossy();

    public double MaxUploadMegabytes => _limits.MaxUploadMegabytes;

    public bool ShowTempoPreviewClampHint => IsLivePreviewEnabled && Settings.Tempo < AudioRanges.MinLivePreviewFactor;

    public bool ShowPitchPreviewClampHint => IsLivePreviewEnabled && Settings.Pitch < AudioRanges.MinLivePreviewFactor;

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
                _isAddTrackExpanded = false;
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
            _isAddTrackExpanded = false;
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
        RunAsync(
            async ct =>
            {
                try
                {
                    _uploadId = Guid.NewGuid();
                    var result = await _jsRuntime.TryInvokeAsync<UploadResult?>(
                        Logger,
                        "soundChanger.uploadSelectedFile",
                        ct,
                        fallback: null,
                        "studio-file-input",
                        _antiforgeryToken.RequestToken ?? string.Empty,
                        _limits.MaxUploadBytes,
                        _uploadId);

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
                            _isAddTrackExpanded = false;
                            PendingScrollToEditor = true;
                            return;
                        }
                    }

                    OperationError = !string.IsNullOrWhiteSpace(result.Error)
                        ? result.Error
                        : MapUploadErrorCode(result.Code);
                }
                finally
                {
                    RefreshLibrary();
                }
            },
            error => OperationError = error,
            UserFacingException.UnreadableAudio().Message);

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

        return RunAsync(
            async ct =>
            {
                YoutubeSearchResults = YoutubeSearchKind == YoutubeSearchKind.Video
                    ? (await _youtubeCatalog.SearchAsync(trimmedQuery, YoutubeSearchScope.Video, ct: ct)).Tracks
                    : await _youtubeCatalog.GetPlaylistTracksAsync(trimmedQuery, ct);

                AreSearchResultsVisible = true;
            },
            error => YoutubeSearchError = error,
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
                _isAddTrackExpanded = false;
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
            Logger.LogWarning("LoadYoutubeTrackAsync enqueue failed (ref: {CorrelationId}) ({Reason}).", correlationId, LogRedaction.DescribeException(ex));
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
            var snapshot = Settings;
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
            Logger.LogWarning("ApplyEffectsAsync enqueue failed (ref: {CorrelationId}) ({Reason}).", correlationId, LogRedaction.DescribeException(ex));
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

    public void SetPitchSemitones(double? value) =>
        UpdateSetting(value, static (s, v) => s with { Pitch = AudioRanges.SemitonesToPitchRatio(v) });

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
        if (_presetsLoaded || IsDisposed || !_presetGate.TryEnter(nameof(LoadUserPresetsAsync), out var generation))
        {
            return false;
        }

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
            Logger.LogWarning("Could not load saved audio presets ({Reason}).", LogRedaction.DescribeException(ex));
            return false;
        }
        finally
        {
            _presetGate.Exit(generation);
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

        var snapshot = Settings;
        return RunAsync(
            async ct =>
            {
                var (saved, updatedList) = await _presetService.SaveAsync(normalizedName, snapshot, ct);
                UserPresets = updatedList ?? AudioPreset.Upsert(UserPresets, saved);
                _presetsLoaded = true;
                NewPresetName = null;
                IsPresetSaveFormOpen = false;
            },
            error => PresetError = error,
            "Could not save the preset. Please try again.",
            gate: _presetGate);
    }

    public Task DeleteUserPresetAsync(string presetId)
    {
        if (IsBusy || IsPresetBusy || IsDisposed || string.IsNullOrWhiteSpace(presetId))
        {
            return Task.CompletedTask;
        }

        return RunAsync(
            async ct =>
            {
                var updatedList = await _presetService.DeleteAsync(presetId, ct);
                UserPresets = updatedList
                    ?? UserPresets.Where(p => !string.Equals(p.Id, presetId, StringComparison.Ordinal)).ToList();
            },
            error => PresetError = error,
            "Could not delete the preset. Please try again.",
            gate: _presetGate);
    }

    public void SetTempo(double? value) => UpdateSetting(value, static (s, v) => s with { Tempo = v });

    public void SetPitch(double? value) => UpdateSetting(value, static (s, v) => s with { Pitch = v });

    public void SetVolume(double? value) =>
        UpdateSetting(value, static (s, v) => s with
        {
            Volume = s.NormalizeLoudness ? Math.Min(v, AudioRanges.MaxNormalizedVolume) : v
        });

    public void SetVolumeDb(double? db)
    {
        if (db is { } value && double.IsFinite(value))
        {
            SetVolume(AudioRanges.VolumeDbToLinear(value));
        }
    }

    public void SetBassGainDb(double? value) => UpdateSetting(value, static (s, v) => s with { BassGainDb = v });

    public void SetQuality(double? value) => UpdateSetting(value, static (s, v) => s with { Quality = v });

    public void ToggleNormalizeLoudness()
    {
        var next = !Settings.NormalizeLoudness;
        Settings = Settings with
        {
            NormalizeLoudness = next,
            Volume = next ? Math.Min(Settings.Volume, AudioRanges.MaxNormalizedVolume) : Settings.Volume
        };
    }

    private void UpdateSetting(double? value, Func<AudioEffectsSettings, double, AudioEffectsSettings> apply)
    {
        if (value is { } v && double.IsFinite(v))
        {
            Settings = apply(Settings, v);
        }
    }

    public void DismissYoutubeSearchError() => YoutubeSearchError = null;

    public void DismissOperationError() => OperationError = null;

    public void ToggleAddTrack()
    {
        if (!HasCurrentTrack || IsUploading)
        {
            return;
        }

        _isAddTrackExpanded = !_isAddTrackExpanded;
    }

    public void ToggleSearchResults() => AreSearchResultsVisible = !AreSearchResultsVisible;

    public void ToggleVersionHistory() => IsVersionHistoryVisible = !IsVersionHistoryVisible;

    protected override void OnBusyChanged(BusyGate gate)
    {
        if (ReferenceEquals(gate, Gate))
        {
            SyncPlayerDock();
        }
    }

    protected override void OnDisposing()
    {
        _workspace.Changed -= NotifyStateChanged;
        _playerDock.OnLeftStudio();
        if (ActiveOperation == StudioOperation.Uploading)
        {
            _ = _jsRuntime.TryInvokeVoidAsync(Logger, "soundChanger.abortUpload", CancellationToken.None);
        }
    }

    internal sealed record UploadResult(string? Status, int? TrackId, string? Error, string? Code = null);

    private sealed record SubmittedStudioJob(
        AudioJobOperation Operation,
        int? ExpectedCurrentTrackId,
        bool AutoSelect);

    public override void SyncFromLibrary()
    {
        RefreshLibrary();
        SyncSubmittedJobs();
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
                    _isAddTrackExpanded = false;
                    PendingScrollToEditor = true;
                }
            }
        }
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

        if (CurrentTrack is null)
        {
            _isAddTrackExpanded = false;
        }
    }
}

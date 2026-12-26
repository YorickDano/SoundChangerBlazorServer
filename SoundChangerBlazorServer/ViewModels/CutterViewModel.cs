using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// State and commands for the waveform cutter page backed directly by the
/// workspace's unified <see cref="IAudioService"/> track library.
/// </summary>
public sealed class CutterViewModel : PageViewModel
{
    public const double MinSelectionSeconds = AudioRanges.MinSelectionSeconds;
    public const double MaxFadeSeconds = AudioRanges.MaxFadeSeconds;
    public const double MaxCrossfadeSeconds = AudioRanges.MaxCrossfadeSeconds;

    private readonly IUserWorkspace _workspace;
    private readonly AudioJobQueue _jobQueue;
    private readonly IAudioService _audioService;
    private readonly NavigationManager _navigationManager;
    private readonly HashSet<Guid> _submittedCutJobIds = [];

    public CutterViewModel(
        IUserWorkspace workspace,
        AudioJobQueue jobQueue,
        IAudioService audioService,
        NavigationManager navigationManager,
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        ILogger<CutterViewModel>? logger = null)
        : base(rateLimiter, userContext, logger ?? NullLogger<CutterViewModel>.Instance)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _jobQueue = jobQueue ?? throw new ArgumentNullException(nameof(jobQueue));
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));

        _audioService.LibraryChanged += HandleWorkspaceChanged;
        _workspace.JobsChanged += HandleWorkspaceChanged;
        RefreshLibrarySnapshots();
        WorkspaceJobs = _workspace.GetJobs();
    }

    public event Action? StateChanged;

    public AudioFile? CurrentFile { get; private set; }

    public IReadOnlyList<AudioFile> LibraryTracks { get; private set; } = [];

    public IReadOnlyList<AudioFile> SavedCuts { get; private set; } = [];

    /// <summary>
    /// Fatal load error when no valid audio file is available to cut.
    /// </summary>
    public string? LoadError { get; private set; }

    /// <summary>
    /// Recoverable error raised by a cut/edit action; rendered inline without
    /// unmounting the cutter UI.
    /// </summary>
    public string? ActionError { get; private set; }

    /// <summary>
    /// Brief inline confirmation message after saving or loading a cut.
    /// </summary>
    public string? StatusMessage { get; private set; }

    public int? NewestCutId { get; private set; }

    public IReadOnlyList<AudioJobSnapshot> WorkspaceJobs { get; private set; } = [];

    public IReadOnlyList<AudioJobSnapshot> ActiveCutJobs =>
        WorkspaceJobs.Where(static j => j.IsActive && j.Operation == AudioJobOperation.Cut).ToArray();

    internal AudioJobHandle? LastSubmittedJob { get; private set; }

    public bool CancelJob(Guid jobId)
    {
        var cancelled = _workspace.CancelJob(jobId);
        if (cancelled)
        {
            _submittedCutJobIds.Remove(jobId);
            WorkspaceJobs = _workspace.GetJobs();
        }

        return cancelled;
    }

    public bool IsReady => CurrentFile is not null && string.IsNullOrEmpty(LoadError);

    public bool IsWaveformUnavailable { get; private set; }

    public double DurationSeconds => CurrentFile?.Duration.TotalSeconds ?? 0;

    public AudioCutMode Mode { get; private set; } = AudioCutMode.KeepSelection;

    public double StartSeconds { get; private set; }

    public double EndSeconds { get; private set; }

    public double FadeInSeconds { get; private set; }

    public double FadeOutSeconds { get; private set; }

    public double CrossfadeSeconds { get; private set; } = 0.15;

    public AudioOutputFormat OutputFormat { get; private set; } = AudioOutputFormat.Mp3;

    public int Mp3BitrateKbps { get; private set; } = AudioRanges.DefaultMp3BitrateKbps;

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        InitializeAsync(trackId: null, cancellationToken);

    public async Task InitializeAsync(int? trackId, CancellationToken cancellationToken = default)
    {
        LoadError = null;
        ActionError = null;
        StatusMessage = null;
        IsWaveformUnavailable = false;

        if (IsDisposed)
        {
            return;
        }

        RefreshLibrarySnapshots();

        var initial = trackId is > 0
            ? LibraryTracks.FirstOrDefault(t => t.Id == trackId.Value) ?? LibraryTracks.LastOrDefault()
            : LibraryTracks.LastOrDefault();

        if (initial is null || string.IsNullOrEmpty(initial.FullPath) || !File.Exists(initial.FullPath))
        {
            CurrentFile = null;
            LoadError = "Open an audio file in Studio before using the cutter.";
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(DisposedToken, cancellationToken);
        AudioFile? ready;
        try
        {
            ready = await EnsureDurationAsync(initial, linkedCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (DisposedToken.IsCancellationRequested)
        {
            return;
        }

        if (ready is null)
        {
            CurrentFile = null;
            LoadError = "Could not read the current audio file.";
            return;
        }

        CurrentFile = ready;
        InitializeDefaultsForCurrentFile(ready);
    }

    public async Task<bool> SelectTrackAsync(int trackId, CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return false;
        }

        var target = _audioService.TryGetById(trackId);
        if (target is null)
        {
            ActionError = "The selected track could not be found in the library.";
            return false;
        }

        return await LoadSourceAsync(
            target,
            failureMessage: "Could not load the selected track into the cutter.",
            statusMessage: null,
            cancellationToken);
    }

    public void SyncRangeFromTimeline(double startSeconds, double endSeconds)
    {
        if (!double.IsFinite(startSeconds) || !double.IsFinite(endSeconds))
        {
            return;
        }

        var max = Math.Max(0, DurationSeconds);
        if (max <= 0)
        {
            StartSeconds = Math.Max(0, startSeconds);
            EndSeconds = Math.Max(StartSeconds, endSeconds);
            return;
        }

        StartSeconds = Math.Clamp(startSeconds, 0, Math.Max(0, max - MinSelectionSeconds));
        EndSeconds = Math.Clamp(endSeconds, Math.Min(max, StartSeconds + MinSelectionSeconds), max);
    }

    public void SetMode(AudioCutMode mode)
    {
        Mode = mode;
        ActionError = null;
    }

    public void SetFadeIn(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return;
        }

        FadeInSeconds = Math.Round(Math.Clamp(seconds, 0, MaxFadeSeconds), 2);
    }

    public void SetFadeOut(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return;
        }

        FadeOutSeconds = Math.Round(Math.Clamp(seconds, 0, MaxFadeSeconds), 2);
    }

    public void SetCrossfade(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return;
        }

        CrossfadeSeconds = Math.Round(Math.Clamp(seconds, 0, MaxCrossfadeSeconds), 2);
    }

    public void SetOutputFormat(AudioOutputFormat format) => OutputFormat = format;

    public void SetMp3BitrateKbps(int bitrateKbps) =>
        Mp3BitrateKbps = AudioRanges.ClampMp3Bitrate(bitrateKbps);

    public Task CutAsync(
        double startSeconds,
        double endSeconds,
        CancellationToken cancellationToken = default)
    {
        if (IsBusy || IsDisposed)
        {
            return Task.CompletedTask;
        }

        if (CurrentFile is not { } source
            || !double.IsFinite(startSeconds)
            || !double.IsFinite(endSeconds)
            || startSeconds < 0
            || endSeconds <= startSeconds)
        {
            ActionError = "Select a valid cut range.";
            return Task.CompletedTask;
        }

        if (Mode == AudioCutMode.RemoveSelection
            && DurationSeconds > 0
            && startSeconds <= 0.02
            && endSeconds >= DurationSeconds - 0.02)
        {
            ActionError = "Cannot remove the entire track — leave at least a small section to keep.";
            return Task.CompletedTask;
        }

        StartSeconds = startSeconds;
        EndSeconds = endSeconds;
        ActionError = null;
        StatusMessage = null;

        try
        {
            var settings = AudioCutSettings.Create(
                startSeconds: startSeconds,
                endSeconds: endSeconds,
                mode: Mode,
                fadeInSeconds: FadeInSeconds,
                fadeOutSeconds: FadeOutSeconds,
                crossfadeSeconds: Mode == AudioCutMode.RemoveSelection ? CrossfadeSeconds : 0,
                outputFormat: OutputFormat,
                mp3BitrateKbps: Mp3BitrateKbps);

            EnsureAllowed(RateLimitedAction.Process);

            var handle = _jobQueue.EnqueueCut(_workspace, source, settings);
            LastSubmittedJob = handle;
            _submittedCutJobIds.Add(handle.Id);
            WorkspaceJobs = _workspace.GetJobs();
        }
        catch (UserFacingException ex)
        {
            ActionError = ex.Message;
        }
        catch (Exception ex)
        {
            ActionError = UiErrorFormatting.WithCorrelationId("Could not cut the audio file.", out var correlationId);
            Logger.LogWarning(ex, "CutAsync enqueue failed (ref: {CorrelationId}).", correlationId);
        }

        return Task.CompletedTask;
    }

    public void OpenCutInStudio(int cutId)
    {
        var cut = _audioService.TryGetById(cutId);

        if (cut is null || string.IsNullOrWhiteSpace(cut.FullPath) || !File.Exists(cut.FullPath))
        {
            ActionError = "The selected cut could not be found.";
            return;
        }

        _navigationManager.NavigateTo($"/?trackId={cut.Id}", forceLoad: false);
    }

    public async Task<bool> LoadCutAsSourceAsync(int cutId, CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return false;
        }

        var cut = _audioService.TryGetById(cutId);
        if (cut is null)
        {
            ActionError = "The selected cut could not be found.";
            return false;
        }

        return await LoadSourceAsync(
            cut,
            failureMessage: "Could not load the selected cut into the cutter.",
            statusMessage: $"Loaded \"{cut.Title}\" for further cutting.",
            cancellationToken);
    }

    public void DeleteCut(int cutId)
    {
        if (IsBusy || IsDisposed)
        {
            return;
        }

        var cut = _audioService.TryGetById(cutId);
        if (cut is null)
        {
            return;
        }

        if (CurrentFile is not null && CurrentFile.Id == cut.Id)
        {
            ActionError = "Switch to another track before deleting the currently loaded source.";
            return;
        }

        RunSync(
            () =>
            {
                _audioService.DeleteTrack(cut.Id);

                if (NewestCutId == cut.Id)
                {
                    NewestCutId = null;
                }

                RefreshLibrarySnapshots();
            },
            error => ActionError = error,
            "Could not delete the selected cut.");
    }

    public void DismissActionError() => ActionError = null;

    public void DismissStatus() => StatusMessage = null;

    public void ReportInteropError() => ActionError = "Could not initialize the audio cutter controls.";

    public bool ReportWaveformUnavailable(string? audioUrl)
    {
        if (string.IsNullOrEmpty(audioUrl)
            || CurrentFile is null
            || !string.Equals(CurrentFile.AudioUrl, audioUrl, StringComparison.Ordinal))
        {
            return false;
        }

        IsWaveformUnavailable = true;
        ActionError = "Waveform preview is unavailable for this track. You can still play and cut using the time inputs.";
        return true;
    }

    protected override void OnDisposing()
    {
        _audioService.LibraryChanged -= HandleWorkspaceChanged;
        _workspace.JobsChanged -= HandleWorkspaceChanged;
    }

    public void SyncFromLibrary()
    {
        if (IsDisposed)
        {
            return;
        }

        RefreshLibrarySnapshots();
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

    private void SyncSubmittedJobs()
    {
        WorkspaceJobs = _workspace.GetJobs();
        if (_submittedCutJobIds.Count == 0)
        {
            return;
        }

        foreach (var jobId in _submittedCutJobIds.ToArray())
        {
            var job = WorkspaceJobs.FirstOrDefault(j => j.Id == jobId);
            if (job is null)
            {
                _submittedCutJobIds.Remove(jobId);
                continue;
            }

            if (!job.IsTerminal)
            {
                continue;
            }

            _submittedCutJobIds.Remove(jobId);

            if (job.Status == AudioJobStatus.Failed)
            {
                ActionError = job.ErrorMessage ?? "Could not cut the audio file.";
                continue;
            }

            if (job.Status == AudioJobStatus.Completed && job.ResultTrackId is { } cutId)
            {
                var cut = _audioService.TryGetById(cutId);
                NewestCutId = cutId;
                StatusMessage = cut is not null ? $"Saved \"{cut.Title}\"." : "Cut saved.";
            }
        }
    }

    private void RefreshLibrarySnapshots()
    {
        LibraryTracks = _audioService.GetTracks();
        SavedCuts = _audioService.GetTracks(AudioFileKind.Cut)
            .OrderByDescending(static t => t.Id)
            .ToArray();

        if (NewestCutId is { } newestId && !SavedCuts.Any(t => t.Id == newestId))
        {
            NewestCutId = null;
        }

        if (CurrentFile is not null && !LibraryTracks.Any(t => t.Id == CurrentFile.Id))
        {
            CurrentFile = null;
            StatusMessage = null;
            LoadError = "The loaded track was removed. Open a track in Studio before using the cutter.";
        }
    }

    private async Task<bool> LoadSourceAsync(
        AudioFile source,
        string failureMessage,
        string? statusMessage,
        CancellationToken cancellationToken)
    {
        if (IsDisposed)
        {
            return false;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(DisposedToken, cancellationToken);
        AudioFile? ready;
        try
        {
            ready = await EnsureDurationAsync(source, linkedCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (DisposedToken.IsCancellationRequested)
        {
            return false;
        }

        if (ready is null)
        {
            ActionError = failureMessage;
            return false;
        }

        CurrentFile = ready;
        ActionError = null;
        StatusMessage = statusMessage;
        IsWaveformUnavailable = false;
        InitializeDefaultsForCurrentFile(ready);
        return true;
    }

    private async Task<AudioFile?> EnsureDurationAsync(AudioFile source, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source.FullPath) || !File.Exists(source.FullPath))
        {
            return null;
        }

        var result = source;
        if (result.SizeBytes <= 0)
        {
            result = result with { SizeBytes = new FileInfo(result.FullPath).Length };
        }

        if (result.Duration <= TimeSpan.Zero)
        {
            try
            {
                var info = await MediaProbe.ProbeOrThrowAsync(result.FullPath, cancellationToken)
                    .ConfigureAwait(false);
                result = result with
                {
                    Duration = info.Duration,
                    SampleRateHz = info.SampleRateHz,
                    Channels = info.Channels
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(
                    "Could not read duration of audio file ({FileSummary}) for cutter: {Reason}",
                    LogRedaction.Summarize(result.FileName), LogRedaction.DescribeException(ex, result.FullPath));
                return null;
            }
        }

        return result;
    }

    private void InitializeDefaultsForCurrentFile(AudioFile file)
    {
        OutputFormat = file.IsMp3 ? AudioOutputFormat.Mp3 : AudioOutputFormat.Wav;
        var total = Math.Max(0, file.Duration.TotalSeconds);

        if (total >= 4.0)
        {
            StartSeconds = Math.Round(total * 0.10, 2);
            EndSeconds = Math.Round(total * 0.90, 2);
        }
        else
        {
            StartSeconds = 0;
            EndSeconds = total;
        }
    }
}

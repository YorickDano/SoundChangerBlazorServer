using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Circuit-scoped (per browser tab) state and orchestration for the persistent bottom
/// player dock rendered by <c>MainLayout</c>. Preserves playback and live preview settings
/// across SPA navigation between Studio, YouTube Music, and Cutter, tracks off-Studio
/// dismissal, and coordinates MP3 download conversion from any page.
/// </summary>
public sealed class PlayerDockState
{
    private readonly AudioJobQueue? _jobQueue;
    private readonly ActionRateLimiter? _rateLimiter;
    private readonly IUserContext? _userContext;
    private readonly ILogger<PlayerDockState> _logger;
    private readonly HashSet<Guid> _pendingConversionJobIds = [];

    public PlayerDockState(
        AudioJobQueue? jobQueue = null,
        ActionRateLimiter? rateLimiter = null,
        IUserContext? userContext = null,
        ILogger<PlayerDockState>? logger = null)
    {
        _jobQueue = jobQueue;
        _rateLimiter = rateLimiter;
        _userContext = userContext;
        _logger = logger ?? NullLogger<PlayerDockState>.Instance;
    }

    public event Action? Changed;

    public AudioFile? Track { get; private set; }

    public AudioEffectsSettings LiveSettings { get; private set; } = AudioEffectsSettings.Default;

    public bool LivePreviewEnabled { get; private set; }

    public bool IsOnStudio { get; private set; } = true;

    public bool IsOnCutter { get; private set; }

    public bool IsHiddenOffStudio { get; private set; }

    public bool IsStudioBusy { get; private set; }

    public bool IsDownloading { get; private set; }

    public string? ErrorMessage { get; private set; }

    internal AudioJobHandle? LastSubmittedDownloadJob { get; private set; }

    public bool IsVisible() =>
        Track is not null && (IsOnStudio || !IsHiddenOffStudio);

    public void UpdateRoute(string relativeUri)
    {
        var path = relativeUri ?? string.Empty;
        var queryOrHash = path.IndexOfAny(['?', '#']);
        if (queryOrHash >= 0)
        {
            path = path[..queryOrHash];
        }

        path = path.Trim('/');
        var onStudio = string.IsNullOrEmpty(path) || YoutubeIds.IsValidVideoId(path);
        var onCutter = string.Equals(path, "cutter", StringComparison.OrdinalIgnoreCase);

        var changed = IsOnStudio != onStudio || IsOnCutter != onCutter;
        IsOnStudio = onStudio;
        IsOnCutter = onCutter;

        if (onStudio && (IsHiddenOffStudio || ErrorMessage is not null))
        {
            IsHiddenOffStudio = false;
            ErrorMessage = null;
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public void SyncFromStudio(
        AudioFile? track,
        AudioEffectsSettings settings,
        bool livePreviewEnabled,
        bool isBusy,
        bool isDownloading)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var trackChanged = Track?.Id != track?.Id
            || !string.Equals(Track?.AudioUrl, track?.AudioUrl, StringComparison.Ordinal);
        var changed = trackChanged
            || LiveSettings != settings
            || LivePreviewEnabled != livePreviewEnabled
            || IsStudioBusy != isBusy
            || IsDownloading != isDownloading
            || (track is not null && IsHiddenOffStudio);

        Track = track;
        LiveSettings = settings;
        LivePreviewEnabled = livePreviewEnabled;
        IsStudioBusy = isBusy;
        IsDownloading = isDownloading;

        if (track is not null)
        {
            IsHiddenOffStudio = false;
        }

        if (trackChanged)
        {
            ErrorMessage = null;
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public void OnLeftStudio()
    {
        if (!IsStudioBusy && !IsDownloading)
        {
            return;
        }

        IsStudioBusy = false;
        IsDownloading = false;
        Changed?.Invoke();
    }

    public void DismissOffStudio()
    {
        if (IsHiddenOffStudio)
        {
            return;
        }

        IsHiddenOffStudio = true;
        ErrorMessage = null;
        Changed?.Invoke();
    }

    private void SetDownloading(bool isDownloading)
    {
        if (IsDownloading == isDownloading)
        {
            return;
        }

        IsDownloading = isDownloading;
        Changed?.Invoke();
    }

    public void SetError(string? message)
    {
        if (string.Equals(ErrorMessage, message, StringComparison.Ordinal))
        {
            return;
        }

        ErrorMessage = message;
        Changed?.Invoke();
    }

    public void SyncWithLibrary(IAudioService audioService)
    {
        ArgumentNullException.ThrowIfNull(audioService);
        if (Track is null)
        {
            return;
        }

        var refreshed = audioService.TryGetById(Track.Id);
        if (refreshed is null)
        {
            Track = null;
            IsHiddenOffStudio = false;
            ErrorMessage = null;
            Changed?.Invoke();
            return;
        }

        if (refreshed != Track)
        {
            Track = refreshed;
            Changed?.Invoke();
        }
    }

    public AudioJobSnapshot? GetActiveConversionJob(IUserWorkspace? workspace, int trackId) =>
        workspace?.GetJobs().FirstOrDefault(j =>
            j.IsActive && j.Operation == AudioJobOperation.ConvertToMp3 && j.SourceTrackId == trackId);

    /// <summary>
    /// Returns completed edits in the selected export format. For originals, returns the ready
    /// <see cref="AudioFile"/> immediately when already MP3 or cached; otherwise enqueues
    /// a background conversion job and returns <see langword="null"/>.
    /// </summary>
    public async Task<AudioFile?> RequestDownloadAsync(
        IUserWorkspace workspace,
        int trackId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (trackId <= 0)
        {
            return null;
        }

        SetError(null);

        try
        {
            var source = workspace.AudioService.TryGetById(trackId);
            if (source is { Kind: AudioFileKind.Effect or AudioFileKind.Cut })
            {
                return source;
            }

            if (!workspace.AudioService.NeedsMp3Conversion(trackId))
            {
                SetDownloading(true);
                try
                {
                    return await workspace.AudioService.ConvertToMp3Async(trackId, cancellationToken);
                }
                finally
                {
                    SetDownloading(false);
                }
            }

            if (GetActiveConversionJob(workspace, trackId) is { } existing)
            {
                _pendingConversionJobIds.Add(existing.Id);
                return null;
            }

            if (source is null)
            {
                SetError("Could not prepare the MP3 download.");
                return null;
            }

            if (_jobQueue is null || _rateLimiter is null || _userContext is null)
            {
                throw new InvalidOperationException("Dock MP3 conversion dependencies are not configured.");
            }

            _rateLimiter.EnsureAllowed(RateLimitedAction.Process, _userContext.Current);

            var handle = _jobQueue.EnqueueConvertToMp3(workspace, source);
            LastSubmittedDownloadJob = handle;
            _pendingConversionJobIds.Add(handle.Id);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (UserFacingException ex)
        {
            SetError(ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            var message = UiErrorFormatting.WithCorrelationId("Could not prepare the MP3 download.", out var correlationId);
            _logger.LogWarning("Dock MP3 download failed ({FailureType}, ref: {CorrelationId}).", ex.GetType().Name, correlationId);
            SetError(message);
            return null;
        }
    }

    /// <summary>
    /// Reconciles pending dock MP3 conversion jobs on workspace job updates,
    /// returning every newly completed <see cref="AudioFile"/> ready for browser download.
    /// </summary>
    public IReadOnlyList<AudioFile> SyncJobsAndTakeCompletedDownloads(IUserWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (_pendingConversionJobIds.Count == 0)
        {
            return [];
        }

        var jobs = workspace.GetJobs();
        List<AudioFile>? completed = null;

        foreach (var jobId in _pendingConversionJobIds.ToArray())
        {
            var job = jobs.FirstOrDefault(j => j.Id == jobId);
            if (job is not null && !job.IsTerminal)
            {
                continue;
            }

            _pendingConversionJobIds.Remove(jobId);

            if (job?.Status == AudioJobStatus.Completed && job.ResultTrackId is { } resultId)
            {
                var mp3 = workspace.AudioService.TryGetById(resultId);
                if (mp3 is not null)
                {
                    (completed ??= []).Add(mp3);
                }
            }
            else if (job?.Status == AudioJobStatus.Failed)
            {
                SetError(job.ErrorMessage ?? "Could not prepare the MP3 download.");
            }
        }

        return completed ?? (IReadOnlyList<AudioFile>)[];
    }
}

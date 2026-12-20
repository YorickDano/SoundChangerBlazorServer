using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// State and commands for the waveform cutter page backed directly by the
/// workspace's unified <see cref="IAudioService"/> track library.
/// </summary>
public sealed class CutterViewModel : IDisposable
{
    public const double MinSelectionSeconds = AudioRanges.MinSelectionSeconds;
    public const double MaxFadeSeconds = AudioRanges.MaxFadeSeconds;
    public const double MaxCrossfadeSeconds = AudioRanges.MaxCrossfadeSeconds;

    private readonly IAudioService _audioService;
    private readonly NavigationManager _navigationManager;
    private readonly ILogger<CutterViewModel> _logger;
    private readonly ActionRateLimiter _rateLimiter;
    private readonly IUserContext _userContext;
    private readonly AccessOptions _accessOptions;
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _disposedToken;
    private bool _disposed;

    public CutterViewModel(
        IAudioService audioService,
        NavigationManager navigationManager,
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        ILogger<CutterViewModel>? logger = null,
        IOptions<AccessOptions>? accessOptions = null)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _logger = logger ?? NullLogger<CutterViewModel>.Instance;
        _accessOptions = accessOptions?.Value ?? new AccessOptions();
        _disposedToken = _cts.Token;

        _audioService.LibraryChanged += HandleLibraryChanged;
        RefreshLibrarySnapshots();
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

    public bool IsCutting { get; private set; }

    public bool IsReady => CurrentFile is not null && string.IsNullOrEmpty(LoadError);

    public double DurationSeconds => CurrentFile?.Duration.TotalSeconds ?? 0;

    public AudioCutMode Mode { get; private set; } = AudioCutMode.KeepSelection;

    public double StartSeconds { get; private set; }

    public double EndSeconds { get; private set; }

    public double FadeInSeconds { get; private set; }

    public double FadeOutSeconds { get; private set; }

    public double CrossfadeSeconds { get; private set; } = 0.15;

    public AudioOutputFormat OutputFormat { get; private set; } = AudioOutputFormat.Mp3;

    public int Mp3BitrateKbps { get; private set; } = AudioRanges.DefaultMp3BitrateKbps;

    public double SelectionDurationSeconds => Math.Max(0, EndSeconds - StartSeconds);

    public double EstimatedOutputSeconds
    {
        get
        {
            if (Mode == AudioCutMode.KeepSelection)
            {
                return SelectionDurationSeconds;
            }

            var partA = Math.Max(0, StartSeconds);
            var partB = Math.Max(0, DurationSeconds - EndSeconds);
            var crossfade = partA > 0 && partB > 0
                ? Math.Min(CrossfadeSeconds, Math.Min(partA, partB))
                : 0;
            return Math.Max(0, partA + partB - crossfade);
        }
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        InitializeAsync(trackId: null, cancellationToken);

    public async Task InitializeAsync(int? trackId, CancellationToken cancellationToken = default)
    {
        LoadError = null;
        ActionError = null;
        StatusMessage = null;

        if (_disposed)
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

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposedToken, cancellationToken);
        AudioFile? ready;
        try
        {
            ready = await EnsureDurationAsync(initial, linkedCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_disposedToken.IsCancellationRequested)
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
        if (IsCutting)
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

    public void SetSelectionRange(double startSeconds, double endSeconds) =>
        SyncRangeFromTimeline(startSeconds, endSeconds);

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

    public async Task CutAsync(
        double startSeconds,
        double endSeconds,
        CancellationToken cancellationToken = default)
    {
        if (IsCutting || _disposed)
        {
            return;
        }

        if (CurrentFile is null
            || !double.IsFinite(startSeconds)
            || !double.IsFinite(endSeconds)
            || startSeconds < 0
            || endSeconds <= startSeconds)
        {
            ActionError = "Select a valid cut range.";
            return;
        }

        if (Mode == AudioCutMode.RemoveSelection
            && DurationSeconds > 0
            && startSeconds <= 0.02
            && endSeconds >= DurationSeconds - 0.02)
        {
            ActionError = "Cannot remove the entire track — leave at least a small section to keep.";
            return;
        }

        StartSeconds = startSeconds;
        EndSeconds = endSeconds;
        IsCutting = true;
        ActionError = null;
        StatusMessage = null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposedToken, cancellationToken);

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

            _accessOptions.EnsureDownloadAllowed(_userContext.Current);
            _rateLimiter.EnsureAllowed(RateLimitedAction.Process, _userContext.Current);

            var cut = await _audioService.CutAsync(CurrentFile.Id, settings, linkedCts.Token);
            NewestCutId = cut.Id;
            StatusMessage = $"Saved \"{cut.Title}\".";
            RefreshLibrarySnapshots();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_disposedToken.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            ActionError = ex.Message;
        }
        catch (Exception ex)
        {
            ActionError = UiErrorFormatting.WithCorrelationId(
                "Could not cut the audio file.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not cut audio file ({FileSummary}, ref: {CorrelationId}).", LogRedaction.Summarize(CurrentFile.FileName), correlationId);
        }
        finally
        {
            IsCutting = false;
        }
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
        if (IsCutting)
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
        if (IsCutting || _disposed)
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

        try
        {
            _audioService.DeleteTrack(cut.Id);

            if (NewestCutId == cut.Id)
            {
                NewestCutId = null;
            }

            ActionError = null;
            RefreshLibrarySnapshots();
        }
        catch (UserFacingException ex)
        {
            ActionError = ex.Message;
        }
        catch (Exception ex)
        {
            ActionError = UiErrorFormatting.WithCorrelationId(
                "Could not delete the selected cut.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not delete cut file ({FileSummary}, ref: {CorrelationId}).", LogRedaction.Summarize(cut.FileName), correlationId);
        }
    }

    public void DismissActionError() => ActionError = null;

    public void DismissStatus() => StatusMessage = null;

    public void ReportInteropError() => ActionError = "Could not initialize the audio cutter controls.";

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

        RefreshLibrarySnapshots();
    }

    private void HandleLibraryChanged()
    {
        if (_disposed)
        {
            return;
        }

        StateChanged?.Invoke();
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
        if (_disposed)
        {
            return false;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposedToken, cancellationToken);
        AudioFile? ready;
        try
        {
            ready = await EnsureDurationAsync(source, linkedCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_disposedToken.IsCancellationRequested)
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
                _logger.LogWarning(
                    ex,
                    "Could not read duration of audio file ({FileSummary}) for cutter.",
                    LogRedaction.Summarize(result.FileName));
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

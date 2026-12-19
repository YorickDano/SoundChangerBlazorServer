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
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// State and commands for the waveform cutter page. The component only forwards
/// UI / JavaScript callbacks and renders this state.
/// </summary>
public sealed class CutterViewModel : IDisposable
{
    public const double MinSelectionSeconds = 0.1;
    public const double MaxFadeSeconds = 5.0;
    public const double MaxCrossfadeSeconds = 2.0;

    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    private readonly CutterService _cutterService;
    private readonly IAudioService _audioService;
    private readonly NavigationManager _navigationManager;
    private readonly ILogger<CutterViewModel> _logger;
    private readonly ActionRateLimiter _rateLimiter;
    private readonly IUserContext _userContext;
    private readonly AccessOptions _accessOptions;
    private readonly List<AudioFile> _savedCuts = [];
    private readonly ViewModelCancellation _lifetime = new();

    public CutterViewModel(
        CutterService cutterService,
        IAudioService audioService,
        NavigationManager navigationManager,
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        ILogger<CutterViewModel>? logger = null,
        IOptions<AccessOptions>? accessOptions = null)
    {
        _cutterService = cutterService ?? throw new ArgumentNullException(nameof(cutterService));
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _logger = logger ?? NullLogger<CutterViewModel>.Instance;
        _accessOptions = accessOptions?.Value ?? new AccessOptions();
    }

    public event Action? StateChanged;

    public AudioFile? CurrentFile { get; private set; }

    public IReadOnlyList<AudioFile> LibraryTracks => _audioService.GetTracks();

    public IReadOnlyList<AudioFile> SavedCuts => _savedCuts;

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

    public string? NewestCutFileName { get; private set; }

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

    public int Mp3BitrateKbps { get; private set; } = AudioProcessor.DefaultMp3BitrateKbps;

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

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        LoadError = null;
        ActionError = null;
        StatusMessage = null;

        var state = await _lifetime.RunLinkedAsync(
            ct => _cutterService.LoadAsync(ct),
            cancellationToken);
        if (state is null)
        {
            return;
        }

        CurrentFile = state.CurrentFile;
        if (state.CurrentFile is null)
        {
            LoadError = state.Error;
        }
        else
        {
            ActionError = state.Error;
            InitializeDefaultsForCurrentFile(state.CurrentFile);
        }

        _savedCuts.Clear();
        _savedCuts.AddRange(state.SavedCuts);
        StateChanged?.Invoke();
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
            StateChanged?.Invoke();
            return false;
        }

        try
        {
            _audioService.SelectTrack(trackId);
        }
        catch (KeyNotFoundException)
        {
            ActionError = "The selected track could not be found in the library.";
            StateChanged?.Invoke();
            return false;
        }

        return await LoadSourceSnapshotAsync(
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

    public void SetSelectionRange(double startSeconds, double endSeconds)
    {
        SyncRangeFromTimeline(startSeconds, endSeconds);
        StateChanged?.Invoke();
    }

    public void SetMode(AudioCutMode mode)
    {
        Mode = mode;
        ActionError = null;
        StateChanged?.Invoke();
    }

    public void SetFadeIn(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return;
        }

        FadeInSeconds = Math.Round(Math.Clamp(seconds, 0, MaxFadeSeconds), 2);
        StateChanged?.Invoke();
    }

    public void SetFadeOut(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return;
        }

        FadeOutSeconds = Math.Round(Math.Clamp(seconds, 0, MaxFadeSeconds), 2);
        StateChanged?.Invoke();
    }

    public void SetCrossfade(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return;
        }

        CrossfadeSeconds = Math.Round(Math.Clamp(seconds, 0, MaxCrossfadeSeconds), 2);
        StateChanged?.Invoke();
    }

    public void SetOutputFormat(AudioOutputFormat format)
    {
        OutputFormat = format;
        StateChanged?.Invoke();
    }

    public void SetMp3BitrateKbps(int bitrateKbps)
    {
        Mp3BitrateKbps = Math.Clamp(bitrateKbps, AudioProcessor.MinMp3BitrateKbps, AudioProcessor.MaxMp3BitrateKbps);
        StateChanged?.Invoke();
    }

    public async Task CutAsync(
        double startSeconds,
        double endSeconds,
        CancellationToken cancellationToken = default)
    {
        if (IsCutting)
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
            StateChanged?.Invoke();
            return;
        }

        if (Mode == AudioCutMode.RemoveSelection
            && DurationSeconds > 0
            && startSeconds <= 0.02
            && endSeconds >= DurationSeconds - 0.02)
        {
            ActionError = "Cannot remove the entire track — leave at least a small section to keep.";
            StateChanged?.Invoke();
            return;
        }

        StartSeconds = startSeconds;
        EndSeconds = endSeconds;
        IsCutting = true;
        ActionError = null;
        StatusMessage = null;
        StateChanged?.Invoke();

        using var linkedCts = _lifetime.CreateLinked(cancellationToken);

        try
        {
            var settings = new AudioCutSettings
            {
                StartSeconds = startSeconds,
                EndSeconds = endSeconds,
                Mode = Mode,
                FadeInSeconds = FadeInSeconds,
                FadeOutSeconds = FadeOutSeconds,
                CrossfadeSeconds = Mode == AudioCutMode.RemoveSelection ? CrossfadeSeconds : 0,
                OutputFormat = OutputFormat,
                Mp3BitrateKbps = Mp3BitrateKbps
            };

            if (_accessOptions.RequireSignInForDownloads && !_userContext.Current.IsAuthenticated)
            {
                throw SignInRequiredException.ForDownloadsAndExports();
            }

            _rateLimiter.EnsureAllowed(RateLimitedAction.Process, _userContext.Current);

            var cut = await _cutterService.CutAsync(CurrentFile, settings, linkedCts.Token);
            _savedCuts.Insert(0, cut);
            NewestCutFileName = cut.FileNameWithoutExtension;
            StatusMessage = $"Saved \"{cut.Title}\".";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            ActionError = ex.UserMessage;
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
            StateChanged?.Invoke();
        }
    }

    public void OpenCutInStudio(string fileNameWithoutExtension)
    {
        var cut = _savedCuts.FirstOrDefault(item => item.FileNameWithoutExtension == fileNameWithoutExtension);

        if (cut is null)
        {
            ActionError = "The selected cut could not be found.";
            StateChanged?.Invoke();
            return;
        }

        if (EnsureInLibraryAndSelect(cut) is null)
        {
            ActionError = "The selected cut could not be found.";
            StateChanged?.Invoke();
            return;
        }

        _navigationManager.NavigateTo("/", forceLoad: false);
    }

    public async Task<bool> LoadCutAsSourceAsync(string fileNameWithoutExtension, CancellationToken cancellationToken = default)
    {
        if (IsCutting)
        {
            return false;
        }

        var cut = _savedCuts.FirstOrDefault(item => item.FileNameWithoutExtension == fileNameWithoutExtension);
        if (cut is null)
        {
            ActionError = "The selected cut could not be found.";
            StateChanged?.Invoke();
            return false;
        }

        var selected = EnsureInLibraryAndSelect(cut);
        if (selected is null)
        {
            ActionError = "The selected cut could not be found.";
            StateChanged?.Invoke();
            return false;
        }

        return await LoadSourceSnapshotAsync(
            selected,
            failureMessage: "Could not load the selected cut into the cutter.",
            statusMessage: $"Loaded \"{selected.Title}\" for further cutting.",
            cancellationToken);
    }

    public async Task DeleteCutAsync(string fileNameWithoutExtension, CancellationToken cancellationToken = default)
    {
        if (IsCutting)
        {
            return;
        }

        var cut = _savedCuts.FirstOrDefault(item => item.FileNameWithoutExtension == fileNameWithoutExtension);
        if (cut is null)
        {
            return;
        }

        if (CurrentFile is not null && PathComparer.Equals(CurrentFile.FullPath, cut.FullPath))
        {
            ActionError = "Switch to another track before deleting the currently loaded source.";
            StateChanged?.Invoke();
            return;
        }

        using var linkedCts = _lifetime.CreateLinked(cancellationToken);

        try
        {
            if (!await _cutterService.DeleteCutAsync(cut, linkedCts.Token))
            {
                ActionError = "Could not delete the selected cut.";
                StateChanged?.Invoke();
                return;
            }

            _savedCuts.Remove(cut);
            if (NewestCutFileName == cut.FileNameWithoutExtension)
            {
                NewestCutFileName = null;
            }

            ActionError = null;
            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ActionError = UiErrorFormatting.WithCorrelationId(
                "Could not delete the selected cut.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not delete cut file ({FileSummary}, ref: {CorrelationId}).", LogRedaction.Summarize(cut.FileName), correlationId);
            StateChanged?.Invoke();
        }
    }

    public void DismissActionError()
    {
        ActionError = null;
        StateChanged?.Invoke();
    }

    public void DismissStatus()
    {
        StatusMessage = null;
        StateChanged?.Invoke();
    }

    public void ReportInteropError()
    {
        ActionError = "Could not initialize the audio cutter controls.";
        StateChanged?.Invoke();
    }

    public void Dispose() => _lifetime.Dispose();

    private async Task<bool> LoadSourceSnapshotAsync(
        AudioFile source,
        string failureMessage,
        string? statusMessage,
        CancellationToken cancellationToken)
    {
        var snapshot = await _lifetime.RunLinkedAsync(
            ct => _cutterService.LoadSnapshotAsync(source, ct),
            cancellationToken);
        if (_lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (snapshot is null)
        {
            ActionError = failureMessage;
            StateChanged?.Invoke();
            return false;
        }

        CurrentFile = snapshot;
        ActionError = null;
        StatusMessage = statusMessage;
        InitializeDefaultsForCurrentFile(snapshot);
        StateChanged?.Invoke();
        return true;
    }

    private AudioFile? EnsureInLibraryAndSelect(AudioFile cut)
    {
        var existing = _audioService.GetTracks()
            .FirstOrDefault(f => PathComparer.Equals(f.FullPath, cut.FullPath));

        if (existing is not null)
        {
            var current = _audioService.TryGetById(existing.Id);
            if (current is not null)
            {
                try
                {
                    _audioService.SelectTrack(current.Id);
                    return current;
                }
                catch (KeyNotFoundException)
                {
                }
            }
        }

        if (string.IsNullOrWhiteSpace(cut.FullPath) || !File.Exists(cut.FullPath))
        {
            return null;
        }

        return _audioService.AddTrack(cut.Clone());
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

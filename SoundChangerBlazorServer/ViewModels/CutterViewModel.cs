using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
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

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly CutterService _cutterService;
    private readonly IAudioService _audioService;
    private readonly NavigationManager _navigationManager;
    private readonly ILogger<CutterViewModel> _logger;
    private readonly ActionRateLimiter _rateLimiter;
    private readonly IUserContext _userContext;
    private readonly List<AudioFile> _cutters = [];
    private readonly ViewModelCancellation _lifetime = new();

    public CutterViewModel(
        CutterService cutterService,
        IAudioService audioService,
        NavigationManager navigationManager,
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        ILogger<CutterViewModel>? logger = null)
    {
        _cutterService = cutterService ?? throw new ArgumentNullException(nameof(cutterService));
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _logger = logger ?? NullLogger<CutterViewModel>.Instance;
    }

    public event Action? StateChanged;

    public AudioFile? CurrentFile { get; private set; }

    public IReadOnlyList<AudioFile> LibraryTracks => _audioService.GetList();

    public IReadOnlyList<AudioFile> Cutters => _cutters;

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

    public int Mp3Bitrate { get; private set; } = AudioProcessor.DefaultMp3Bitrate;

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

        _cutters.Clear();
        _cutters.AddRange(state.Cutters);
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

        _audioService.ReturnTo(trackId);
        var snapshot = await _lifetime.RunLinkedAsync(
            ct => _cutterService.LoadSnapshotAsync(target, ct),
            cancellationToken);
        if (_lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        if (snapshot is null)
        {
            ActionError = "Could not load the selected track into the cutter.";
            StateChanged?.Invoke();
            return false;
        }

        CurrentFile = snapshot;
        ActionError = null;
        StatusMessage = null;
        InitializeDefaultsForCurrentFile(snapshot);
        StateChanged?.Invoke();
        return true;
    }

    public void UpdateRange(double startSeconds, double endSeconds)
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

    public void ApplyPreset(double startSeconds, double endSeconds)
    {
        UpdateRange(startSeconds, endSeconds);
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

        FadeInSeconds = Math.Round(Math.Clamp(seconds, 0, 5.0), 2);
        StateChanged?.Invoke();
    }

    public void SetFadeOut(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return;
        }

        FadeOutSeconds = Math.Round(Math.Clamp(seconds, 0, 5.0), 2);
        StateChanged?.Invoke();
    }

    public void SetCrossfade(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return;
        }

        CrossfadeSeconds = Math.Round(Math.Clamp(seconds, 0, 2.0), 2);
        StateChanged?.Invoke();
    }

    public void SetOutputFormat(AudioOutputFormat format)
    {
        OutputFormat = format;
        StateChanged?.Invoke();
    }

    public void SetMp3Bitrate(int bitrate)
    {
        Mp3Bitrate = Math.Clamp(bitrate, AudioProcessor.MinMp3Bitrate, AudioProcessor.MaxMp3Bitrate);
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
                Mp3Bitrate = Mp3Bitrate
            };

            _rateLimiter.EnsureAllowed(RateLimitedAction.Process, _userContext.Current);

            var cutter = await _cutterService.CutAsync(CurrentFile, settings, linkedCts.Token);
            _cutters.Insert(0, cutter);
            NewestCutFileName = cutter.FileName;
            StatusMessage = $"Saved \"{cutter.Title}\".";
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
            _logger.LogWarning(ex, "Could not cut audio file '{FilePath}' (ref: {CorrelationId}).", CurrentFile.FilePath, correlationId);
        }
        finally
        {
            IsCutting = false;
            StateChanged?.Invoke();
        }
    }

    public void Edit(string fileName)
    {
        var file = _cutters.FirstOrDefault(cutter => cutter.FileName == fileName);

        if (file is null)
        {
            ActionError = "The selected cut could not be found.";
            StateChanged?.Invoke();
            return;
        }

        EnsureInLibraryAndSelect(file);
        _navigationManager.NavigateTo("/", forceLoad: false);
    }

    public async Task<bool> LoadCutAsSourceAsync(string fileName, CancellationToken cancellationToken = default)
    {
        if (IsCutting)
        {
            return false;
        }

        var file = _cutters.FirstOrDefault(cutter => cutter.FileName == fileName);
        if (file is null || !File.Exists(file.FilePath))
        {
            ActionError = "The selected cut could not be found on disk.";
            StateChanged?.Invoke();
            return false;
        }

        var selected = EnsureInLibraryAndSelect(file);
        var snapshot = await _lifetime.RunLinkedAsync(
            ct => _cutterService.LoadSnapshotAsync(selected, ct),
            cancellationToken);
        if (_lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        if (snapshot is null)
        {
            ActionError = "Could not load the selected cut into the cutter.";
            StateChanged?.Invoke();
            return false;
        }

        CurrentFile = snapshot;
        ActionError = null;
        StatusMessage = $"Loaded \"{snapshot.Title}\" for further cutting.";
        InitializeDefaultsForCurrentFile(snapshot);
        StateChanged?.Invoke();
        return true;
    }

    public async Task DeleteCutAsync(string fileName, CancellationToken cancellationToken = default)
    {
        if (IsCutting)
        {
            return;
        }

        var file = _cutters.FirstOrDefault(cutter => cutter.FileName == fileName);
        if (file is null)
        {
            return;
        }

        if (CurrentFile is not null && PathComparer.Equals(CurrentFile.FilePath, file.FilePath))
        {
            ActionError = "Switch to another track before deleting the currently loaded source.";
            StateChanged?.Invoke();
            return;
        }

        using var linkedCts = _lifetime.CreateLinked(cancellationToken);

        try
        {
            if (!await _cutterService.DeleteCutAsync(file, linkedCts.Token))
            {
                ActionError = "Could not delete the selected cut.";
                StateChanged?.Invoke();
                return;
            }

            _cutters.Remove(file);
            if (NewestCutFileName == file.FileName)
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
            _logger.LogWarning(ex, "Could not delete cut file '{FilePath}' (ref: {CorrelationId}).", file.FilePath, correlationId);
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

    private AudioFile EnsureInLibraryAndSelect(AudioFile cut)
    {
        var existing = _audioService.GetList()
            .FirstOrDefault(f => PathComparer.Equals(f.FilePath, cut.FilePath));

        if (existing is not null)
        {
            _audioService.ReturnTo(existing.Id);
            return existing;
        }

        var copy = new AudioFile();
        cut.CopyTo(copy);
        _audioService.AddAudio(copy);
        return _audioService.GetCurrentFile();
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

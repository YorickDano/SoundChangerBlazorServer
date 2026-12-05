using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;
using SoundChangerBlazorServer.Services;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// State and commands for the cutter page. The component only forwards the
/// JavaScript cut callback and renders this state.
/// </summary>
public sealed class CutterViewModel
{
    private readonly CutterService _cutterService;
    private readonly IAudioService _audioService;
    private readonly NavigationManager _navigationManager;
    private readonly ILogger<CutterViewModel> _logger;
    private readonly List<AudioFile> _cutters = [];

    public CutterViewModel(
        CutterService cutterService,
        IAudioService audioService,
        NavigationManager navigationManager,
        ILogger<CutterViewModel>? logger = null)
    {
        _cutterService = cutterService ?? throw new ArgumentNullException(nameof(cutterService));
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _logger = logger ?? NullLogger<CutterViewModel>.Instance;
    }

    public event Action? StateChanged;

    public AudioFile? CurrentFile { get; private set; }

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

    public bool IsCutting { get; private set; }

    public bool IsReady => CurrentFile is not null && string.IsNullOrEmpty(LoadError);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        LoadError = null;
        ActionError = null;

        var state = await _cutterService.LoadAsync(cancellationToken);

        CurrentFile = state.CurrentFile;
        if (state.CurrentFile is null)
        {
            LoadError = state.Error;
        }
        else
        {
            ActionError = state.Error;
        }

        _cutters.Clear();
        _cutters.AddRange(state.Cutters);
        StateChanged?.Invoke();
    }

    public async Task CutAsync(double startSeconds, double endSeconds)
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

        IsCutting = true;
        ActionError = null;
        StateChanged?.Invoke();

        try
        {
            var cutter = await _cutterService.CutAsync(CurrentFile, startSeconds, endSeconds);
            _cutters.Insert(0, cutter);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not cut audio file '{FilePath}'.", CurrentFile.FilePath);
            ActionError = "Could not cut the audio file.";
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

        _audioService.AddAudio(file);
        _navigationManager.NavigateTo("/", forceLoad: false);
    }

    public void DismissActionError()
    {
        ActionError = null;
        StateChanged?.Invoke();
    }

    public void ReportInteropError()
    {
        ActionError = "Could not initialize the audio cutter controls.";
        StateChanged?.Invoke();
    }
}

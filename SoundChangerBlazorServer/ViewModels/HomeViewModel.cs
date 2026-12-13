using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// State and commands for the main audio page. The page is responsible only
/// for binding controls to the properties and commands exposed here.
/// </summary>
public sealed class HomeViewModel : IDisposable
{
    private readonly IAudioService _audioService;
    private readonly AudioUploadService _audioUploadService;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly NavigationManager _navigationManager;
    private readonly ILogger<HomeViewModel> _logger;
    private readonly ActionRateLimiter _rateLimiter;
    private readonly IUserContext _userContext;
    private readonly ViewModelCancellation _lifetime = new();

    private string? _youtubeSearch;

    public HomeViewModel(
        IAudioService audioService,
        AudioUploadService audioUploadService,
        IYoutubeDownloader youtubeDownloader,
        NavigationManager navigationManager,
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        ILogger<HomeViewModel>? logger = null)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _audioUploadService = audioUploadService ?? throw new ArgumentNullException(nameof(audioUploadService));
        _youtubeDownloader = youtubeDownloader ?? throw new ArgumentNullException(nameof(youtubeDownloader));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _logger = logger ?? NullLogger<HomeViewModel>.Instance;
    }

    public AudioFile CurrentFile { get; private set; } = new();

    public IReadOnlyList<AudioFile> AudioFiles { get; private set; } = [];

    public IReadOnlyList<YoutubeVideo>? Videos { get; private set; }

    public AudioFileChangeSettings Settings { get; } = new();

    public bool IsLoading { get; private set; }

    public bool IsLivePreviewEnabled { get; private set; } = false;

    public bool AreVideosHidden { get; private set; } = true;

    public bool ArePreviousFilesVisible { get; private set; }

    public bool PendingScrollToEditor { get; private set; }

    public string? UploadError { get; private set; }

    public string? YoutubeSearchError { get; private set; }

    public string? EffectsError { get; private set; }

    public string? LibraryError { get; private set; }

    public string? YoutubeSearch
    {
        get => _youtubeSearch;
        set
        {
            _youtubeSearch = value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                YoutubeSearchError = null;
            }
        }
    }

    public string YoutubeSearchType { get; set; } = "video";

    public bool HasVideos => Videos is not null;

    public bool HasCurrentFile => CurrentFile.Created;

    public bool HasPreviousFiles => AudioFiles.Count > 0;

    public bool CanReturnToPrevious => _audioService.CanReturnToPrevious();

    public bool ShowMp3Bitrate => Settings.OutputFormat == AudioOutputFormat.Mp3;

    public double MinTempo => AudioProcessor.MinTempo;

    public double MaxTempo => AudioProcessor.MaxTempo;

    public double MinPitch => AudioProcessor.MinPitch;

    public double MaxPitch => AudioProcessor.MaxPitch;

    public double MinLivePreviewTempo => AudioProcessor.MinLivePreviewTempo;

    public double MinLivePreviewPitch => AudioProcessor.MinLivePreviewPitch;

    public bool ShowTempoPreviewClampHint => IsLivePreviewEnabled && Settings.Tempo < AudioProcessor.MinLivePreviewTempo;

    public bool ShowPitchPreviewClampHint => IsLivePreviewEnabled && Settings.Pitch < AudioProcessor.MinLivePreviewPitch;

    public string VideosToggleText => AreVideosHidden ? "Show videos" : "Hide videos";

    public bool IsCurrentFile(int id) => CurrentFile.Created && CurrentFile.Id == id;

    public bool ConsumePendingScrollToEditor()
    {
        if (!PendingScrollToEditor || !HasCurrentFile)
        {
            return false;
        }

        PendingScrollToEditor = false;
        return true;
    }

    public async Task InitializeAsync(string? videoId)
    {
        Refresh();

        if (!YoutubeIdValidator.IsValidVideoId(videoId))
        {
            return;
        }

        var existing = AudioFiles.FirstOrDefault(file => file.VideoId == videoId && !file.IsChanged);

        if (existing is not null)
        {
            YoutubeSearchError = null;
            try
            {
                _audioService.ReturnTo(existing.Id);
                PendingScrollToEditor = true;
            }
            catch (Exception ex)
            {
                YoutubeSearchError = UiErrorFormatting.WithCorrelationId(
                    "Could not switch to the selected track.",
                    out var correlationId);
                _logger.LogWarning(ex, "Could not switch to existing track '{VideoId}' (ref: {CorrelationId}).", videoId, correlationId);
            }

            Refresh();
        }
        else
        {
            await ModifyVideoAsync(videoId!);
        }

        _navigationManager.NavigateTo("/", forceLoad: false);
    }

    public async Task UploadAsync(InputFileChangeEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (IsLoading)
        {
            return;
        }

        UploadError = null;
        IsLoading = true;

        try
        {
            EnsureAllowed(RateLimitedAction.Upload);
            var audioFile = await _audioUploadService.ReadAsync(e.File, _lifetime.Token);
            _audioService.AddAudio(audioFile);
            PendingScrollToEditor = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            UploadError = ex.UserMessage;
        }
        catch (IOException ex)
        {
            UploadError = UiErrorFormatting.WithCorrelationId(
                "Could not read the selected file. Make sure it is within the size limit and accessible.",
                out var correlationId);
            _logger.LogWarning(ex, "Upload failed for '{FileName}' (ref: {CorrelationId}).", e.File.Name, correlationId);
        }
        catch (Exception ex)
        {
            UploadError = UiErrorFormatting.WithCorrelationId(
                "Could not open the selected file. Please choose a valid audio file.",
                out var correlationId);
            _logger.LogWarning(ex, "Failed to upload or convert '{FileName}' (ref: {CorrelationId}).", e.File.Name, correlationId);
        }
        finally
        {
            Refresh();
        }
    }

    public async Task SearchYoutubeAsync()
    {
        if (IsLoading)
        {
            return;
        }

        YoutubeSearchError = null;

        if (string.IsNullOrWhiteSpace(YoutubeSearch))
        {
            YoutubeSearchError = "Enter a song title, URL, or playlist to search.";
            return;
        }

        IsLoading = true;

        try
        {
            EnsureAllowed(RateLimitedAction.Search);
            var query = YoutubeSearch.Trim();
            Videos = YoutubeSearchType == "video"
                ? (await _youtubeDownloader.GetVideosAsync(query, _lifetime.Token)).ToList()
                : (await _youtubeDownloader.GetPlaylistAsync(query, _lifetime.Token)).Videos.ToList();

            AreVideosHidden = false;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            YoutubeSearchError = ex.UserMessage;
        }
        catch (Exception ex)
        {
            YoutubeSearchError = UiErrorFormatting.WithCorrelationId(
                "YouTube search failed. Please try again.",
                out var correlationId);
            _logger.LogWarning(ex, "YouTube search failed for query '{Query}' (ref: {CorrelationId}).", YoutubeSearch, correlationId);
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task ModifyVideoAsync(string videoId)
    {
        if (IsLoading)
        {
            return;
        }

        YoutubeSearchError = null;
        IsLoading = true;

        try
        {
            if (!_audioService.HasLoadedVideo(videoId))
            {
                EnsureAllowed(RateLimitedAction.Download);
            }

            var loaded = await _audioService.LoadAudio(videoId, _lifetime.Token);

            if (loaded)
            {
                PendingScrollToEditor = true;
            }
            else
            {
                YoutubeSearchError = "Could not download this track. It may be unavailable or blocked by YouTube.";
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            YoutubeSearchError = ex.UserMessage;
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
            Refresh();
        }
    }

    public void ReturnTo(int id)
    {
        LibraryError = null;

        try
        {
            _audioService.ReturnTo(id);
            PendingScrollToEditor = true;
        }
        catch (Exception ex)
        {
            LibraryError = UiErrorFormatting.WithCorrelationId(
                "Could not switch to the selected version.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not switch to audio id {AudioId} (ref: {CorrelationId}).", id, correlationId);
        }

        Refresh();
    }

    public void ReturnToPrevious()
    {
        EffectsError = null;
        _audioService.ReturnToPrevious();
        Refresh();
    }

    public async Task ChangeSoundAsync()
    {
        if (IsLoading)
        {
            return;
        }

        EffectsError = null;
        IsLoading = true;

        try
        {
            if (!CurrentFile.Created)
            {
                throw new InvalidOperationException("No audio file is loaded.");
            }

            EnsureAllowed(RateLimitedAction.Process);
            Settings.Normalize();
            await _audioService.ChangeSound(CurrentFile.Id, Settings, _lifetime.Token);
            // Reset live preview sliders back to neutral so the newly rendered
            // track is not double-processed when played immediately.
            Settings.ResetEffects();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            EffectsError = ex.UserMessage;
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
            Refresh();
        }
    }

    public void Delete(int id)
    {
        LibraryError = null;

        try
        {
            _audioService.Delete(id);
        }
        catch (Exception ex)
        {
            LibraryError = UiErrorFormatting.WithCorrelationId(
                "Could not delete the selected version.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not delete audio id {AudioId} (ref: {CorrelationId}).", id, correlationId);
        }

        Refresh();
    }

    public void ResetSettings() => Settings.ResetEffects();

    public void ToggleLivePreview() => IsLivePreviewEnabled = !IsLivePreviewEnabled;

    public void SetTempo(double? value)
    {
        if (value is { } tempo)
        {
            Settings.Tempo = tempo;
        }
    }

    public void SetPitch(double? value)
    {
        if (value is { } pitch)
        {
            Settings.Pitch = pitch;
        }
    }

    public void SetVolume(double? value)
    {
        if (value is { } volume)
        {
            Settings.Volume = volume;
        }
    }

    public void SetBass(double? value)
    {
        if (value is { } bass)
        {
            Settings.Bass = bass;
        }
    }

    public void SetQuality(double? value)
    {
        if (value is { } quality)
        {
            Settings.Quality = quality;
        }
    }

    public void DismissUploadError() => UploadError = null;

    public void DismissYoutubeSearchError() => YoutubeSearchError = null;

    public void DismissEffectsError() => EffectsError = null;

    public void DismissLibraryError() => LibraryError = null;

    public void ToggleVideos() => AreVideosHidden = !AreVideosHidden;

    public void TogglePreviousFiles() => ArePreviousFilesVisible = !ArePreviousFilesVisible;

    public void Dispose() => _lifetime.Dispose();

    private void EnsureAllowed(RateLimitedAction action) =>
        _rateLimiter.EnsureAllowed(action, _userContext.Current);

    private void Refresh()
    {
        CurrentFile = _audioService.GetCurrentFile();
        AudioFiles = _audioService.GetList();
        IsLoading = false;
    }
}

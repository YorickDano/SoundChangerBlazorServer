using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Services;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// State and commands for the main audio page. The page is responsible only
/// for binding controls to the properties and commands exposed here.
/// </summary>
public sealed class HomeViewModel
{
    private readonly IAudioService _audioService;
    private readonly AudioUploadService _audioUploadService;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly NavigationManager _navigationManager;
    private readonly ILogger<HomeViewModel> _logger;
    private readonly ActionRateLimiter _rateLimiter;
    private readonly IUserContext _userContext;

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

    public bool IsLivePreviewEnabled { get; private set; } = true;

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
                _logger.LogWarning(ex, "Could not switch to existing track '{VideoId}'.", videoId);
                YoutubeSearchError = "Could not switch to the selected track.";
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
            var audioFile = await _audioUploadService.ReadAsync(e.File);
            _audioService.AddAudio(audioFile);
            PendingScrollToEditor = true;
        }
        catch (UserFacingException ex)
        {
            UploadError = ex.Message;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Upload failed for '{FileName}'.", e.File.Name);
            UploadError = "Could not read the selected file. Make sure it is within the size limit and accessible.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to upload or convert '{FileName}'.", e.File.Name);
            UploadError = "Could not open the selected file. Please choose a valid audio file.";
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
                ? (await _youtubeDownloader.GetVideosAsync(query)).ToList()
                : (await _youtubeDownloader.GetPlaylistAsync(query)).Videos.ToList();

            AreVideosHidden = false;
        }
        catch (UserFacingException ex)
        {
            YoutubeSearchError = ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "YouTube search failed for query '{Query}'.", YoutubeSearch);
            YoutubeSearchError = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "YouTube search failed for query '{Query}'.", YoutubeSearch);
            YoutubeSearchError = "YouTube search failed. Please try again.";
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

            var loaded = await _audioService.LoadAudio(videoId);

            if (loaded)
            {
                PendingScrollToEditor = true;
            }
            else
            {
                YoutubeSearchError = "Could not download this track. It may be unavailable or blocked by YouTube.";
            }
        }
        catch (UserFacingException ex)
        {
            YoutubeSearchError = ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Could not load YouTube track '{VideoId}'.", videoId);
            YoutubeSearchError = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load YouTube track '{VideoId}'.", videoId);
            YoutubeSearchError = "Could not load this YouTube track.";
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
            _logger.LogWarning(ex, "Could not switch to audio id {AudioId}.", id);
            LibraryError = "Could not switch to the selected version.";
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
            await _audioService.ChangeSound(CurrentFile.Id, Settings);
            // Reset live preview sliders back to neutral so the newly rendered
            // track is not double-processed when played immediately.
            Settings.ResetEffects();
        }
        catch (UserFacingException ex)
        {
            EffectsError = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Audio processing failed.");
            EffectsError = "Could not process the audio file. Please try again.";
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
            _logger.LogWarning(ex, "Could not delete audio id {AudioId}.", id);
            LibraryError = "Could not delete the selected version.";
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

    private void EnsureAllowed(RateLimitedAction action) =>
        _rateLimiter.EnsureAllowed(action, _userContext.Current);

    private void Refresh()
    {
        CurrentFile = _audioService.GetCurrentFile();
        AudioFiles = _audioService.GetList();
        IsLoading = false;
    }
}

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// Browser-facing actions for the sticky audio player. The component owns only
/// the markup and lifecycle; download preparation happens here.
/// </summary>
public sealed class AudioPlayerViewModel : IDisposable
{
    private readonly IAudioService _audioService;
    private readonly IJSRuntime _jsRuntime;
    private readonly ActionRateLimiter _rateLimiter;
    private readonly IUserContext _userContext;
    private readonly ILogger<AudioPlayerViewModel> _logger;
    private readonly ViewModelCancellation _lifetime = new();

    public AudioPlayerViewModel(
        IAudioService audioService,
        IJSRuntime jsRuntime,
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        ILogger<AudioPlayerViewModel>? logger = null)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _jsRuntime = jsRuntime ?? throw new ArgumentNullException(nameof(jsRuntime));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _logger = logger ?? NullLogger<AudioPlayerViewModel>.Instance;
    }

    public string? ErrorMessage { get; private set; }

    public bool IsDownloading { get; private set; }

    public void ClearError() => ErrorMessage = null;

    public Task DownloadAsync() => DownloadAsync(sourceId: null);

    public async Task DownloadAsync(int? sourceId)
    {
        if (IsDownloading || _lifetime.IsDisposed)
        {
            return;
        }

        IsDownloading = true;
        ErrorMessage = null;

        try
        {
            if (_audioService.NeedsMp3Conversion(sourceId))
            {
                _rateLimiter.EnsureAllowed(RateLimitedAction.Process, _userContext.Current);
            }

            var mp3File = sourceId is > 0
                ? await _audioService.ConvertToMp3(sourceId.Value, _lifetime.Token)
                : await _audioService.ConvertCurrentToMp3(_lifetime.Token);

            await _jsRuntime.InvokeVoidAsync(
                "downloadFileFromFile",
                _lifetime.Token,
                mp3File.Title + mp3File.Extension,
                mp3File.AudioUrl);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (UserFacingException ex)
        {
            ErrorMessage = ex.UserMessage;
        }
        catch (Exception ex)
        {
            ErrorMessage = UiErrorFormatting.WithCorrelationId(
                "Could not prepare the MP3 download.",
                out var correlationId);
            _logger.LogWarning(ex, "Could not prepare track download (ref: {CorrelationId}).", correlationId);
        }
        finally
        {
            IsDownloading = false;
        }
    }

    public async Task SetInitialVolumeAsync(double volume)
    {
        try
        {
            await _jsRuntime.InvokeVoidAsync("setAudioVolume", "audioPlayer", volume);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (TaskCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose() => _lifetime.Dispose();
}

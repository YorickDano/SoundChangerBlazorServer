using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// Browser-facing actions for the sticky Studio player dock. The component owns
/// only markup and lifecycle; MP3 download preparation happens here.
/// </summary>
public sealed class StudioPlayerDockViewModel : IDisposable
{
    private readonly IAudioService _audioService;
    private readonly IJSRuntime _jsRuntime;
    private readonly ActionRateLimiter _rateLimiter;
    private readonly IUserContext _userContext;
    private readonly AccessOptions _accessOptions;
    private readonly ILogger<StudioPlayerDockViewModel> _logger;
    private readonly ViewModelCancellation _lifetime = new();

    public StudioPlayerDockViewModel(
        IAudioService audioService,
        IJSRuntime jsRuntime,
        ActionRateLimiter rateLimiter,
        IUserContext userContext,
        ILogger<StudioPlayerDockViewModel>? logger = null,
        IOptions<AccessOptions>? accessOptions = null)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _jsRuntime = jsRuntime ?? throw new ArgumentNullException(nameof(jsRuntime));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _logger = logger ?? NullLogger<StudioPlayerDockViewModel>.Instance;
        _accessOptions = accessOptions?.Value ?? new AccessOptions();
    }

    public string? ErrorMessage { get; private set; }

    public bool IsDownloading { get; private set; }

    public void ClearError() => ErrorMessage = null;

    public async Task DownloadAsync(int? sourceId = null)
    {
        if (IsDownloading || _lifetime.IsDisposed)
        {
            return;
        }

        IsDownloading = true;
        ErrorMessage = null;

        try
        {
            if (_accessOptions.RequireSignInForDownloads && !_userContext.Current.IsAuthenticated)
            {
                throw SignInRequiredException.ForDownloadsAndExports();
            }

            if (_audioService.NeedsMp3Conversion(sourceId))
            {
                _rateLimiter.EnsureAllowed(RateLimitedAction.Process, _userContext.Current);
            }

            var mp3File = sourceId is > 0
                ? await _audioService.ConvertToMp3Async(sourceId.Value, _lifetime.Token)
                : await _audioService.ConvertCurrentToMp3Async(_lifetime.Token);

            var downloadName = $"{AudioFileName.Sanitize(mp3File.Title)}{mp3File.Extension}";
            await _jsRuntime.InvokeVoidAsync(
                "soundChanger.triggerDownload",
                _lifetime.Token,
                downloadName,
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

    public void Dispose() => _lifetime.Dispose();
}

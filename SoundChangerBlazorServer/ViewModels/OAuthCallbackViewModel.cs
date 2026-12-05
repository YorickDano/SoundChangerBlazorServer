using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// Completes the Google OAuth redirect: validates state, exchanges the code
/// and stores the resulting tokens.
/// </summary>
public sealed class OAuthCallbackViewModel
{
    private readonly ITokenStorageService _tokenStorage;
    private readonly IGoogleTokenService _googleTokenService;
    private readonly OAuthStateService _stateService;
    private readonly TimeProvider _timeProvider;
    private readonly NavigationManager _navigationManager;
    private readonly ILogger<OAuthCallbackViewModel> _logger;

    private bool _processed;

    public OAuthCallbackViewModel(
        ITokenStorageService tokenStorage,
        IGoogleTokenService googleTokenService,
        OAuthStateService stateService,
        TimeProvider timeProvider,
        NavigationManager navigationManager,
        ILogger<OAuthCallbackViewModel>? logger = null)
    {
        _tokenStorage = tokenStorage ?? throw new ArgumentNullException(nameof(tokenStorage));
        _googleTokenService = googleTokenService ?? throw new ArgumentNullException(nameof(googleTokenService));
        _stateService = stateService ?? throw new ArgumentNullException(nameof(stateService));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _logger = logger ?? NullLogger<OAuthCallbackViewModel>.Instance;
    }

    public string Status { get; private set; } = "Processing authentication...";

    public bool IsError { get; private set; }

    public async Task ProcessAsync()
    {
        if (_processed)
        {
            return;
        }

        _processed = true;

        try
        {
            var uri = _navigationManager.ToAbsoluteUri(_navigationManager.Uri);
            var query = QueryHelpers.ParseQuery(uri.Query);

            var code = GetValue(query, "code");
            var error = GetValue(query, "error");
            var state = GetValue(query, "state");

            if (!_stateService.Validate(state))
            {
                SetError("Invalid or expired authorization request. Please start again.");
                return;
            }

            if (!string.IsNullOrEmpty(error))
            {
                SetError($"Authentication error: {error}");
                return;
            }

            if (string.IsNullOrEmpty(code))
            {
                SetError("No authorization code received.");
                return;
            }

            var tokens = await _googleTokenService.ExchangeCodeAsync(code);

            if (string.IsNullOrEmpty(tokens.AccessToken))
            {
                throw new InvalidOperationException("Google did not return an access token.");
            }

            var lifetimeSeconds = tokens.ExpiresIn > 0 ? tokens.ExpiresIn : 3600;

            await _tokenStorage.StoreTokensAsync(
                tokens.AccessToken,
                tokens.RefreshToken,
                _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(lifetimeSeconds));

            Status = "Authentication successful! Redirecting...";
            _navigationManager.NavigateTo("/youtubemusic", forceLoad: true);
        }
        catch (NavigationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OAuth callback processing failed.");
            SetError($"Error: {ex.Message}");
        }
    }

    private static string? GetValue(
        Dictionary<string, StringValues> query,
        string key) =>
        query.TryGetValue(key, out var values) ? values.FirstOrDefault() : null;

    private void SetError(string message)
    {
        Status = message;
        IsError = true;
    }
}

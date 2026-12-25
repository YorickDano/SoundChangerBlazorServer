using Google.Apis.Auth.OAuth2.Flows;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.YouTube;

namespace SoundChangerBlazorServer.Services.OAuth;

/// <summary>
/// Manages local cleanup and best-effort Google grant revocation when a user
/// disconnects YouTube Music.
/// </summary>
public sealed class YoutubeConnectionService
{
    private readonly IOAuthTokenStore _tokenStore;
    private readonly IYoutubeTracksStore _tracksStore;
    private readonly IAuthorizationCodeFlow? _oauthFlow;
    private readonly ILogger<YoutubeConnectionService> _logger;

    public YoutubeConnectionService(
        IOAuthTokenStore tokenStore,
        IYoutubeTracksStore tracksStore,
        ILogger<YoutubeConnectionService> logger,
        IAuthorizationCodeFlow? oauthFlow = null)
    {
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _tracksStore = tracksStore ?? throw new ArgumentNullException(nameof(tracksStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _oauthFlow = oauthFlow;
    }

    public async Task DisconnectAsync(string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var tokens = await _tokenStore.GetTokensAsync(userId, cancellationToken).ConfigureAwait(false);

        await _tokenStore.ClearTokensAsync(userId, cancellationToken).ConfigureAwait(false);
        await _tracksStore.ClearAsync(userId, cancellationToken).ConfigureAwait(false);

        // Revoking a Google refresh token revokes the whole grant for this client ID, including sign-in scopes.
        await TryRevokeTokenAsync(
            _oauthFlow,
            userId,
            tokens?.RefreshToken,
            tokens?.AccessToken,
            _logger,
            "Local YouTube connection cleared, but Google OAuth revocation failed.",
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task TryRevokeTokenAsync(
        IAuthorizationCodeFlow? oauthFlow,
        string userId,
        string? refreshToken,
        string? accessToken,
        ILogger? logger,
        string failureMessage,
        CancellationToken cancellationToken)
    {
        var tokenToRevoke = !string.IsNullOrWhiteSpace(refreshToken)
            ? refreshToken
            : accessToken;

        if (string.IsNullOrWhiteSpace(tokenToRevoke) || oauthFlow is null)
        {
            return;
        }

        try
        {
            await oauthFlow.RevokeTokenAsync(userId, tokenToRevoke, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Log only the exception type so raw Google error payloads or transport details never enter logs.
            logger?.LogWarning("{Message} ({FailureType}).", failureMessage, ex.GetType().Name);
        }
    }
}

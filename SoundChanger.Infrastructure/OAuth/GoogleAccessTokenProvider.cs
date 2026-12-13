using SoundChanger.Core.OAuth;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class GoogleAccessTokenProvider : IGoogleAccessTokenProvider
{
    private static readonly TimeSpan ExpiryBuffer = TimeSpan.FromMinutes(2);

    private readonly IUserContext _userContext;
    private readonly IOAuthTokenStore _tokenStore;
    private readonly IGoogleOAuthClient _oauthClient;
    private readonly TimeProvider _timeProvider;
    private readonly UserRefreshLockRegistry _refreshLocks;

    public GoogleAccessTokenProvider(
        IUserContext userContext,
        IOAuthTokenStore tokenStore,
        IGoogleOAuthClient oauthClient,
        TimeProvider timeProvider,
        UserRefreshLockRegistry refreshLocks)
    {
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _oauthClient = oauthClient ?? throw new ArgumentNullException(nameof(oauthClient));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _refreshLocks = refreshLocks ?? throw new ArgumentNullException(nameof(refreshLocks));
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        if (!_userContext.IsAuthenticated || string.IsNullOrWhiteSpace(_userContext.UserId))
        {
            throw new UnauthorizedAccessException("Sign in with Google to access YouTube Music likes.");
        }

        var userId = _userContext.UserId;
        var (validAccessToken, refreshToken) = await ReadValidOrRefreshableTokensAsync(userId, cancellationToken)
            .ConfigureAwait(false);
        if (validAccessToken is not null)
        {
            return validAccessToken;
        }

        var userLock = _refreshLocks.GetLock(userId);
        await userLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-check after acquiring the per-user lock so concurrent tabs reuse
            // the freshly refreshed token instead of sending duplicate requests.
            (validAccessToken, refreshToken) = await ReadValidOrRefreshableTokensAsync(userId, cancellationToken)
                .ConfigureAwait(false);
            if (validAccessToken is not null)
            {
                return validAccessToken;
            }

            try
            {
                var token = await _oauthClient.RefreshTokenAsync(refreshToken!, cancellationToken)
                                              .ConfigureAwait(false);
                var accessTokenValue = token.AccessToken
                    ?? throw new InvalidOperationException("Google did not return an access token.");

                var lifetimeSeconds = token.ExpiresInSeconds > 0
                    ? token.ExpiresInSeconds
                    : GoogleTokenResponse.DefaultExpiresInSeconds;

                await _tokenStore.StoreTokensAsync(
                    userId,
                    accessTokenValue,
                    token.RefreshToken ?? refreshToken,
                    _timeProvider.GetUtcNow().AddSeconds(lifetimeSeconds),
                    token.Scope,
                    cancellationToken)
                    .ConfigureAwait(false);

                return accessTokenValue;
            }
            catch (GoogleOAuthException ex) when (ex.IsInvalidGrant)
            {
                await _tokenStore.ClearTokensAsync(userId, cancellationToken).ConfigureAwait(false);
                throw new UnauthorizedAccessException(
                    "Your YouTube Music connection expired. Please reconnect your account.",
                    ex);
            }
        }
        finally
        {
            userLock.Release();
        }
    }

    private async Task<(string? ValidAccessToken, string? RefreshToken)> ReadValidOrRefreshableTokensAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var stored = await _tokenStore.GetTokensAsync(userId, cancellationToken).ConfigureAwait(false);

        if (stored is not null && IsTokenValid(stored.AccessToken, stored.ExpiresAtUtc))
        {
            return (stored.AccessToken, stored.RefreshToken);
        }

        if (string.IsNullOrEmpty(stored?.RefreshToken))
        {
            throw new UnauthorizedAccessException("User is not authorized. Please connect YouTube Music first.");
        }

        return (null, stored.RefreshToken);
    }

    private bool IsTokenValid(string? accessToken, DateTimeOffset expiresAtUtc) =>
        !string.IsNullOrEmpty(accessToken)
        && expiresAtUtc > _timeProvider.GetUtcNow().Add(ExpiryBuffer);
}

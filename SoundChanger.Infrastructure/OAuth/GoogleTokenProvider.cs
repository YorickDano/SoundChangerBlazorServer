using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Tenancy;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class GoogleTokenProvider : ITokenProvider
{
    private static readonly TimeSpan ExpiryBuffer = TimeSpan.FromMinutes(2);

    private readonly IUserContext _userContext;
    private readonly ITokenStorageService _tokenStorageService;
    private readonly IGoogleTokenService _googleTokenService;
    private readonly TimeProvider _timeProvider;
    private readonly UserRefreshLockRegistry _refreshLocks;

    public GoogleTokenProvider(
        IUserContext userContext,
        ITokenStorageService tokenStorageService,
        IGoogleTokenService googleTokenService,
        TimeProvider timeProvider,
        UserRefreshLockRegistry refreshLocks)
    {
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _tokenStorageService = tokenStorageService ?? throw new ArgumentNullException(nameof(tokenStorageService));
        _googleTokenService = googleTokenService ?? throw new ArgumentNullException(nameof(googleTokenService));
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
        var (accessToken, refreshToken, expiresAt) = await _tokenStorageService
            .GetTokensAsync(userId, cancellationToken)
            .ConfigureAwait(false);

        if (IsTokenValid(accessToken, expiresAt))
        {
            return accessToken!;
        }

        if (string.IsNullOrEmpty(refreshToken))
        {
            throw new UnauthorizedAccessException("User is not authorized. Please connect YouTube Music first.");
        }

        var userLock = _refreshLocks.GetLock(userId);
        await userLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-check after acquiring the per-user lock so concurrent tabs reuse
            // the freshly refreshed token instead of sending duplicate requests.
            (accessToken, refreshToken, expiresAt) = await _tokenStorageService
                .GetTokensAsync(userId, cancellationToken)
                .ConfigureAwait(false);

            if (IsTokenValid(accessToken, expiresAt))
            {
                return accessToken!;
            }

            if (string.IsNullOrEmpty(refreshToken))
            {
                throw new UnauthorizedAccessException("User is not authorized. Please connect YouTube Music first.");
            }

            try
            {
                var token = await _googleTokenService.RefreshTokenAsync(refreshToken, cancellationToken)
                                                     .ConfigureAwait(false);
                var accessTokenValue = token.AccessToken
                    ?? throw new InvalidOperationException("Google did not return an access token.");

                var lifetimeSeconds = token.ExpiresIn > 0 ? token.ExpiresIn : 3600;

                await _tokenStorageService.StoreTokensAsync(
                    userId,
                    accessTokenValue,
                    token.RefreshToken ?? refreshToken,
                    _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(lifetimeSeconds),
                    token.Scope,
                    cancellationToken)
                    .ConfigureAwait(false);

                return accessTokenValue;
            }
            catch (Exception ex) when (IsInvalidGrant(ex))
            {
                await _tokenStorageService.ClearTokensAsync(userId, cancellationToken).ConfigureAwait(false);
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

    private bool IsTokenValid(string? accessToken, DateTime expiresAt) =>
        !string.IsNullOrEmpty(accessToken)
        && expiresAt > _timeProvider.GetUtcNow().UtcDateTime.Add(ExpiryBuffer);

    private static bool IsInvalidGrant(Exception ex) =>
        ex.Message.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase);
}

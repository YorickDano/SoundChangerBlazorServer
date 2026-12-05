using System.Runtime.CompilerServices;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class GoogleTokenProvider : ITokenProvider
{
    private static readonly TimeSpan ExpiryBuffer = TimeSpan.FromMinutes(2);
    private static readonly ConditionalWeakTable<ITokenStorageService, SemaphoreSlim> RefreshLocks = new();

    private readonly ITokenStorageService _tokenStorageService;
    private readonly IGoogleTokenService _googleTokenService;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshLock;

    public GoogleTokenProvider(
        ITokenStorageService tokenStorageService,
        IGoogleTokenService googleTokenService,
        TimeProvider timeProvider)
    {
        _tokenStorageService = tokenStorageService ?? throw new ArgumentNullException(nameof(tokenStorageService));
        _googleTokenService = googleTokenService ?? throw new ArgumentNullException(nameof(googleTokenService));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _refreshLock = RefreshLocks.GetValue(_tokenStorageService, _ => new SemaphoreSlim(1, 1));
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var (accessToken, refreshToken, expiresAt) = await _tokenStorageService.GetTokensAsync()
                                                                               .ConfigureAwait(false);

        if (IsTokenValid(accessToken, expiresAt))
        {
            return accessToken!;
        }

        if (string.IsNullOrEmpty(refreshToken))
        {
            throw new UnauthorizedAccessException("User is not authorized. Please authorize first.");
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-check after acquiring the lock so concurrent callers reuse the
            // freshly refreshed token instead of sending duplicate requests.
            (accessToken, refreshToken, expiresAt) = await _tokenStorageService.GetTokensAsync()
                                                                               .ConfigureAwait(false);

            if (IsTokenValid(accessToken, expiresAt))
            {
                return accessToken!;
            }

            if (string.IsNullOrEmpty(refreshToken))
            {
                throw new UnauthorizedAccessException("User is not authorized. Please authorize first.");
            }

            var token = await _googleTokenService.RefreshTokenAsync(refreshToken, cancellationToken)
                                                 .ConfigureAwait(false);
            var accessTokenValue = token.AccessToken
                ?? throw new InvalidOperationException("Google did not return an access token.");

            var lifetimeSeconds = token.ExpiresIn > 0 ? token.ExpiresIn : 3600;

            await _tokenStorageService.StoreTokensAsync(
                accessTokenValue,
                token.RefreshToken ?? refreshToken,
                _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(lifetimeSeconds))
                .ConfigureAwait(false);

            return accessTokenValue;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private bool IsTokenValid(string? accessToken, DateTime expiresAt) =>
        !string.IsNullOrEmpty(accessToken)
        && expiresAt > _timeProvider.GetUtcNow().UtcDateTime.Add(ExpiryBuffer);
}

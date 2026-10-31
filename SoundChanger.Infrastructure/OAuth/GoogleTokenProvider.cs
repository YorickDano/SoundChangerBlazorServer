using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class GoogleTokenProvider : ITokenProvider
{
    private static readonly TimeSpan ExpiryBuffer = TimeSpan.FromMinutes(2);

    private readonly ITokenStorageService _tokenStorageService;
    private readonly IGoogleTokenService _googleTokenService;
    private readonly TimeProvider _timeProvider;

    public GoogleTokenProvider(ITokenStorageService tokenStorageService,
                               IGoogleTokenService googleTokenService,
                               TimeProvider timeProvider)
    {
        _tokenStorageService = tokenStorageService ?? throw new ArgumentNullException(nameof(tokenStorageService));
        _googleTokenService = googleTokenService ?? throw new ArgumentNullException(nameof(googleTokenService));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task<string> GetAccessTokenAsync()
    {
        var (accessToken, refreshToken, expiresAt) = await _tokenStorageService.GetTokensAsync()
                                                                               .ConfigureAwait(false);

        if (!string.IsNullOrEmpty(accessToken)
            && expiresAt > _timeProvider.GetUtcNow().UtcDateTime.Add(ExpiryBuffer))
        {
            return accessToken;
        }

        if (string.IsNullOrEmpty(refreshToken))
        {
            throw new UnauthorizedAccessException("User is not authorized. Please authorize first.");
        }

        var token = await _googleTokenService.RefreshTokenAsync(refreshToken)
                                             .ConfigureAwait(false);
        var accessTokenValue = token.AccessToken
            ?? throw new InvalidOperationException("Google did not return an access token.");

        await _tokenStorageService.StoreTokensAsync(
            accessTokenValue,
            token.RefreshToken ?? refreshToken,
            _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(token.ExpiresIn))
            .ConfigureAwait(false);

        return accessTokenValue;
    }
}

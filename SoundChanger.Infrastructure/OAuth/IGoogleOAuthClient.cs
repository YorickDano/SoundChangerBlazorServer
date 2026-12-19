namespace SoundChanger.Infrastructure.OAuth;

public interface IGoogleOAuthClient
{
    Task<GoogleTokenResponse> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        CancellationToken cancellationToken = default) =>
        ExchangeCodeAsync(code, codeVerifier, redirectUri: null, cancellationToken);

    Task<GoogleTokenResponse> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        string? redirectUri,
        CancellationToken cancellationToken = default);

    Task<GoogleTokenResponse> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default);

    Task RevokeAsync(
        string token,
        CancellationToken cancellationToken = default);
}

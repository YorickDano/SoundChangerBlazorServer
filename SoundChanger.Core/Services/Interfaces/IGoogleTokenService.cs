using SoundChanger.Core.Models;

namespace SoundChanger.Core.Services.Interfaces;

public interface IGoogleTokenService
{
    Task<GoogleTokenResponse> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        CancellationToken cancellationToken = default);

    Task<GoogleTokenResponse> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default);

    Task RevokeAsync(
        string token,
        CancellationToken cancellationToken = default);
}

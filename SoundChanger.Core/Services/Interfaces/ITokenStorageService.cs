namespace SoundChanger.Core.Services.Interfaces;

public interface ITokenStorageService
{
    Task StoreTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken,
        DateTime expiresAtUtc,
        string? scopes = null,
        CancellationToken cancellationToken = default);

    Task<(string? AccessToken, string? RefreshToken, DateTime ExpiresAt)> GetTokensAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task ClearTokensAsync(
        string userId,
        CancellationToken cancellationToken = default);
}

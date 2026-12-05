namespace SoundChanger.Core.Services.Interfaces;

public interface ITokenStorageService
{
    Task StoreTokensAsync(string accessToken, string? refreshToken, DateTime expiresAt);

    Task<(string? AccessToken, string? RefreshToken, DateTime ExpiresAt)> GetTokensAsync();

    Task ClearTokensAsync() => Task.CompletedTask;
}

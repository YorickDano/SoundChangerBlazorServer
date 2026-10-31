using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Tests.TestHelpers;

internal sealed class FakeTokenStorageService : ITokenStorageService
{
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public DateTime ExpiresAt { get; set; } = DateTime.MinValue;
    public int StoreCalls { get; private set; }

    public Task StoreTokensAsync(string accessToken, string? refreshToken, DateTime expiresAt)
    {
        AccessToken = accessToken;
        RefreshToken = refreshToken ?? RefreshToken;
        ExpiresAt = expiresAt;
        StoreCalls++;
        return Task.CompletedTask;
    }

    public Task<(string? AccessToken, string? RefreshToken, DateTime ExpiresAt)> GetTokensAsync() =>
        Task.FromResult((AccessToken, RefreshToken, ExpiresAt));
}

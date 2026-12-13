using SoundChanger.Core.OAuth;

namespace SoundChanger.Core.Services.Interfaces;

public interface IOAuthTokenStore
{
    Task StoreTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken,
        DateTimeOffset expiresAtUtc,
        string? scopes = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads and decrypts stored tokens for <paramref name="userId"/>.
    /// Returns <see langword="null"/> when no tokens exist or when stored tokens
    /// cannot be unprotected (in which case the unusable row is automatically cleared).
    /// </summary>
    Task<StoredOAuthTokens?> GetTokensAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task ClearTokensAsync(
        string userId,
        CancellationToken cancellationToken = default);
}

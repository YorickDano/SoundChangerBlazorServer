namespace SoundChanger.Infrastructure.OAuth;

public interface IOAuthTokenStore
{
    Task StoreTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken,
        DateTimeOffset expiresAtUtc,
        string? scopes = null,
        CancellationToken cancellationToken = default);

    /// <summary>Updates an existing connection only. Returns false if it was disconnected.</summary>
    Task<bool> TryUpdateRefreshedTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken,
        DateTimeOffset expiresAtUtc,
        string? scopes = null,
        CancellationToken cancellationToken = default);

    /// <summary>Checks row existence without decrypting credentials.</summary>
    Task<bool> HasTokensAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads and decrypts stored tokens for <paramref name="userId"/>.
    /// Returns <see langword="null"/> when no tokens exist or when stored tokens
    /// cannot be decrypted. The row is kept in case the key ring is restored.
    /// </summary>
    Task<StoredOAuthTokens?> GetTokensAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task ClearTokensAsync(
        string userId,
        CancellationToken cancellationToken = default);
}

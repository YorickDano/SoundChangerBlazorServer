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

    /// <summary>Returns the saved credentials, or null if the connection changed during refresh.</summary>
    Task<StoredOAuthTokens?> TryUpdateRefreshedTokensAsync(
        string userId,
        StoredOAuthTokens expectedTokens,
        StoredOAuthTokens refreshed,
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

    /// <summary>Clears only the credentials used by the failed request, including its refresh token.</summary>
    Task<bool> ClearTokensAsync(
        string userId,
        StoredOAuthTokens expectedTokens,
        CancellationToken cancellationToken = default);

    /// <summary>Unconditional removal for an explicit disconnect.</summary>
    Task ClearTokensAsync(
        string userId,
        CancellationToken cancellationToken = default);
}

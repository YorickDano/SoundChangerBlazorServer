using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class TokenStorageService : ITokenStorageService
{
    private const string CacheKey = "YouTubeTokens";
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(30);

    private readonly IDataProtector _protector;
    private readonly IMemoryCache _cache;
    private readonly ILogger<TokenStorageService> _logger;
    private readonly Lock _sync = new();

    public TokenStorageService(
        IDataProtectionProvider provider,
        IMemoryCache cache,
        ILogger<TokenStorageService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _protector = provider.CreateProtector("TokenStorage");
        _logger = logger ?? NullLogger<TokenStorageService>.Instance;
    }

    public Task StoreTokensAsync(string accessToken, string? refreshToken, DateTime expiresAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        lock (_sync)
        {
            _cache.TryGetValue<TokenData>(CacheKey, out var existing);

            // Google only returns a refresh token on the first consent. Keep the
            // previously stored one when a later response does not include it.
            var encryptedRefreshToken = existing?.EncryptedRefreshToken;
            if (!string.IsNullOrWhiteSpace(refreshToken))
            {
                encryptedRefreshToken = _protector.Protect(refreshToken);
            }

            _cache.Set(CacheKey, new TokenData
            {
                AccessToken = accessToken,
                EncryptedRefreshToken = encryptedRefreshToken,
                ExpiresAt = expiresAt
            }, CacheLifetime);
        }

        return Task.CompletedTask;
    }

    public Task<(string? AccessToken, string? RefreshToken, DateTime ExpiresAt)> GetTokensAsync()
    {
        TokenData? tokenData;
        string? refreshToken = null;

        lock (_sync)
        {
            if (!_cache.TryGetValue<TokenData>(CacheKey, out tokenData) || tokenData is null)
            {
                return Task.FromResult<(string?, string?, DateTime)>((null, null, DateTime.MinValue));
            }

            if (!string.IsNullOrWhiteSpace(tokenData.EncryptedRefreshToken))
            {
                try
                {
                    refreshToken = _protector.Unprotect(tokenData.EncryptedRefreshToken);
                }
                catch (Exception ex)
                {
                    // The data protection key was replaced. Drop the unusable
                    // refresh token but keep any still-valid access token.
                    _logger.LogWarning(ex, "Could not unprotect stored refresh token; dropping it.");
                    tokenData.EncryptedRefreshToken = null;
                }
            }
        }

        return Task.FromResult<(string?, string?, DateTime)>(
            (tokenData.AccessToken, refreshToken, tokenData.ExpiresAt));
    }

    public Task ClearTokensAsync()
    {
        lock (_sync)
        {
            _cache.Remove(CacheKey);
        }

        return Task.CompletedTask;
    }

    private sealed class TokenData
    {
        public string AccessToken { get; set; } = string.Empty;
        public string? EncryptedRefreshToken { get; set; }
        public DateTime ExpiresAt { get; set; }
    }
}

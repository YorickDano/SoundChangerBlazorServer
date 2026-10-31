using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.OAuth
{
    public class TokenStorageService : ITokenStorageService
    {
        private const string CacheKey = "YouTubeTokens";
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(30);

        private readonly IDataProtector _protector;
        private readonly IMemoryCache _cache;

        public TokenStorageService(IDataProtectionProvider provider, IMemoryCache cache)
        {
            _protector = provider.CreateProtector("TokenStorage");
            _cache = cache;
        }

        public Task StoreTokensAsync(string accessToken, string? refreshToken, DateTime expiresAt)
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

            return Task.CompletedTask;
        }

        public Task<(string? AccessToken, string? RefreshToken, DateTime ExpiresAt)> GetTokensAsync()
        {
            if (!_cache.TryGetValue<TokenData>(CacheKey, out var tokenData) || tokenData is null)
            {
                return Task.FromResult<(string?, string?, DateTime)>((null, null, DateTime.MinValue));
            }

            string? refreshToken = null;

            if (!string.IsNullOrWhiteSpace(tokenData.EncryptedRefreshToken))
            {
                try
                {
                    refreshToken = _protector.Unprotect(tokenData.EncryptedRefreshToken);
                }
                catch
                {
                    // The data protection key was replaced. Drop the unusable
                    // refresh token but keep any still-valid access token.
                    tokenData.EncryptedRefreshToken = null;
                }
            }

            return Task.FromResult<(string?, string?, DateTime)>(
                (tokenData.AccessToken, refreshToken, tokenData.ExpiresAt));
        }

        private sealed class TokenData
        {
            public string AccessToken { get; set; } = string.Empty;
            public string? EncryptedRefreshToken { get; set; }
            public DateTime ExpiresAt { get; set; }
        }
    }
}

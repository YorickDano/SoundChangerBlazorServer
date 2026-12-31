using System.Collections.Concurrent;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using SoundChanger.Infrastructure.Caching;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class GoogleAccessTokenProvider
{
    private static readonly TimeSpan ExpiryBuffer = TimeSpan.FromMinutes(2);
    private const long DefaultExpiresInSeconds = 3600;

    private readonly IOAuthTokenStore _tokenStore;
    private readonly TimeProvider _timeProvider;
    private readonly IAuthorizationCodeFlow? _oauthFlow;
    private readonly ConcurrentDictionary<string, CancellableFlight<StoredOAuthTokens>> _refreshes = new(StringComparer.Ordinal);

    public GoogleAccessTokenProvider(
        IOAuthTokenStore tokenStore,
        TimeProvider timeProvider,
        IAuthorizationCodeFlow? oauthFlow = null)
    {
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _oauthFlow = oauthFlow;
    }

    public async Task<string> GetAccessTokenAsync(string userId, CancellationToken cancellationToken = default) =>
        (await GetValidTokensAsync(userId, cancellationToken).ConfigureAwait(false)).AccessToken!;

    internal async Task<StoredOAuthTokens> GetValidTokensAsync(string userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var stored = await ReadTokensAsync(userId, cancellationToken)
            .ConfigureAwait(false);
        if (IsTokenValid(stored.AccessToken, stored.ExpiresAtUtc))
        {
            return stored;
        }

        return await CancellableFlight<StoredOAuthTokens>
            .RunAsync(_refreshes, userId, ct => RefreshAsync(userId, ct), cancelWhenAbandoned: true, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<StoredOAuthTokens> RefreshAsync(string userId, CancellationToken cancellationToken)
    {
        var stored = await ReadTokensAsync(userId, cancellationToken)
            .ConfigureAwait(false);
        if (IsTokenValid(stored.AccessToken, stored.ExpiresAtUtc))
        {
            return stored;
        }

        if (string.IsNullOrEmpty(stored.RefreshToken))
        {
            throw new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonNoTokens);
        }

        if (_oauthFlow is null)
        {
            throw new InvalidOperationException("Google OAuth is not configured.");
        }

        try
        {
            var token = await _oauthFlow
                .RefreshTokenAsync(userId, stored.RefreshToken, cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(token.AccessToken))
            {
                throw new InvalidOperationException("Google returned an empty access token.");
            }

            var expiresInSeconds = token.ExpiresInSeconds is > 0
                ? token.ExpiresInSeconds.Value
                : DefaultExpiresInSeconds;
            var expiresAtUtc = _timeProvider.GetUtcNow().AddSeconds(expiresInSeconds);

            var updated = await _tokenStore.TryUpdateRefreshedTokensAsync(
                userId,
                stored,
                token.AccessToken,
                token.RefreshToken,
                expiresAtUtc,
                token.Scope,
                cancellationToken)
                .ConfigureAwait(false);

            if (!updated)
            {
                throw new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonNoTokens);
            }

            return new StoredOAuthTokens(
                token.AccessToken,
                string.IsNullOrWhiteSpace(token.RefreshToken) ? stored.RefreshToken : token.RefreshToken,
                expiresAtUtc);
        }
        catch (TokenResponseException ex) when (string.Equals(ex.Error?.Error, "invalid_grant", StringComparison.OrdinalIgnoreCase))
        {
            await _tokenStore.ClearTokensAsync(userId, stored, cancellationToken).ConfigureAwait(false);
            throw new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonInvalidGrant, ex);
        }
    }

    private async Task<StoredOAuthTokens> ReadTokensAsync(string userId, CancellationToken cancellationToken) =>
        await _tokenStore.GetTokensAsync(userId, cancellationToken).ConfigureAwait(false)
            ?? throw new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonNoTokens);

    private bool IsTokenValid(string? accessToken, DateTimeOffset expiresAtUtc) =>
        !string.IsNullOrEmpty(accessToken)
        && expiresAtUtc > _timeProvider.GetUtcNow().Add(ExpiryBuffer);
}

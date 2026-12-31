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
        if (IsTokenValid(stored))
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
        if (IsTokenValid(stored))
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

            var refreshed = new StoredOAuthTokens(token.AccessToken, token.RefreshToken, expiresAtUtc);
            return await _tokenStore.TryUpdateRefreshedTokensAsync(userId, stored, refreshed, token.Scope, cancellationToken)
                .ConfigureAwait(false)
                ?? await ReadValidReplacementAsync(userId, cancellationToken).ConfigureAwait(false)
                ?? throw new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonNoTokens);
        }
        catch (TokenResponseException ex) when (string.Equals(ex.Error?.Error, "invalid_grant", StringComparison.OrdinalIgnoreCase))
        {
            return await ClearRejectedTokensAsync(userId, stored, cancellationToken).ConfigureAwait(false)
                ?? throw new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonInvalidGrant, ex);
        }
    }

    // A concurrent reconnect can replace the grant while the request is in flight.
    internal async Task<StoredOAuthTokens?> ClearRejectedTokensAsync(
        string userId, StoredOAuthTokens rejected, CancellationToken cancellationToken)
    {
        if (await _tokenStore.ClearTokensAsync(userId, rejected, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return await ReadValidReplacementAsync(userId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<StoredOAuthTokens?> ReadValidReplacementAsync(string userId, CancellationToken cancellationToken)
    {
        var current = await _tokenStore.GetTokensAsync(userId, cancellationToken).ConfigureAwait(false);
        return current is not null && IsTokenValid(current) ? current : null;
    }

    private async Task<StoredOAuthTokens> ReadTokensAsync(string userId, CancellationToken cancellationToken) =>
        await _tokenStore.GetTokensAsync(userId, cancellationToken).ConfigureAwait(false)
            ?? throw new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonNoTokens);

    private bool IsTokenValid(StoredOAuthTokens tokens) =>
        !string.IsNullOrEmpty(tokens.AccessToken)
        && tokens.ExpiresAtUtc > _timeProvider.GetUtcNow().Add(ExpiryBuffer);
}

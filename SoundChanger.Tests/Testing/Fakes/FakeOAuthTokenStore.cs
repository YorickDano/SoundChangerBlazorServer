using System.Collections.Concurrent;
using SoundChanger.Infrastructure.OAuth;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeOAuthTokenStore : IOAuthTokenStore
{
    private readonly ConcurrentDictionary<string, StoredOAuthTokens> _tokens = new(StringComparer.Ordinal);
    private int _storeCalls;
    private int _updateCalls;
    private int _clearCalls;

    public int UpdateCalls => Volatile.Read(ref _updateCalls);
    public int StoreCalls => Volatile.Read(ref _storeCalls);
    public int ClearCalls => Volatile.Read(ref _clearCalls);

    public FakeOAuthTokenStore Seed(
        string userId,
        string? accessToken,
        string? refreshToken = null,
        DateTimeOffset? expiresAtUtc = null)
    {
        _tokens[userId] = new StoredOAuthTokens(
            accessToken,
            refreshToken,
            expiresAtUtc ?? DateTimeOffset.MinValue);
        return this;
    }

    public Task StoreTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken,
        DateTimeOffset expiresAtUtc,
        string? scopes = null,
        CancellationToken cancellationToken = default)
    {
        _tokens.AddOrUpdate(
            userId,
            _ => new StoredOAuthTokens(accessToken, refreshToken, expiresAtUtc),
            (_, existing) => new StoredOAuthTokens(accessToken, refreshToken ?? existing.RefreshToken, expiresAtUtc));
        Interlocked.Increment(ref _storeCalls);
        return Task.CompletedTask;
    }

    public Task<bool> TryUpdateRefreshedTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken,
        DateTimeOffset expiresAtUtc,
        string? scopes = null,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _updateCalls);
        while (_tokens.TryGetValue(userId, out var existing))
        {
            var updated = new StoredOAuthTokens(accessToken,
                string.IsNullOrWhiteSpace(refreshToken) ? existing.RefreshToken : refreshToken, expiresAtUtc);
            if (_tokens.TryUpdate(userId, updated, existing))
            {
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    public Task<bool> HasTokensAsync(string userId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_tokens.ContainsKey(userId));

    public Task<StoredOAuthTokens?> GetTokensAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_tokens.TryGetValue(userId, out var tokens) ? tokens : null);
    }

    public Task ClearTokensAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        _tokens.TryRemove(userId, out _);
        Interlocked.Increment(ref _clearCalls);
        return Task.CompletedTask;
    }
}

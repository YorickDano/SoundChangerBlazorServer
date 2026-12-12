using System.Collections.Concurrent;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeTokenStorageService : ITokenStorageService
{
    private sealed record StoredToken(string? AccessToken, string? RefreshToken, DateTime ExpiresAt);

    private readonly ConcurrentDictionary<string, StoredToken> _tokens = new(StringComparer.Ordinal);
    private int _storeCalls;
    private int _clearCalls;

    public int StoreCalls => Volatile.Read(ref _storeCalls);
    public int ClearCalls => Volatile.Read(ref _clearCalls);

    public FakeTokenStorageService Seed(
        string userId,
        string? accessToken,
        string? refreshToken = null,
        DateTime? expiresAt = null)
    {
        _tokens[userId] = new StoredToken(accessToken, refreshToken, expiresAt ?? DateTime.MinValue);
        return this;
    }

    public Task StoreTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken,
        DateTime expiresAtUtc,
        string? scopes = null,
        CancellationToken cancellationToken = default)
    {
        _tokens.AddOrUpdate(
            userId,
            _ => new StoredToken(accessToken, refreshToken, expiresAtUtc),
            (_, existing) => new StoredToken(accessToken, refreshToken ?? existing.RefreshToken, expiresAtUtc));
        Interlocked.Increment(ref _storeCalls);
        return Task.CompletedTask;
    }

    public Task<(string? AccessToken, string? RefreshToken, DateTime ExpiresAt)> GetTokensAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (_tokens.TryGetValue(userId, out var token))
        {
            return Task.FromResult((token.AccessToken, token.RefreshToken, token.ExpiresAt));
        }

        return Task.FromResult<(string?, string?, DateTime)>((null, null, DateTime.MinValue));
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

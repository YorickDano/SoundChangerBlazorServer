using System.Collections.Concurrent;
using SoundChanger.Infrastructure.Persistence;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeSessionCutoffStore : ISessionCutoffStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cutoffs = new(StringComparer.Ordinal);

    public Task<bool> IsRevokedAsync(
        string userId,
        DateTimeOffset authTime,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(_cutoffs.TryGetValue(userId, out var cutoff) && authTime.ToUniversalTime() < cutoff);

    public Task RevokeAllAsync(
        string userId,
        DateTimeOffset notBeforeUtc,
        CancellationToken cancellationToken = default)
    {
        var utc = notBeforeUtc.ToUniversalTime();
        _cutoffs.AddOrUpdate(userId, utc, (_, existing) => existing > utc ? existing : utc);
        return Task.CompletedTask;
    }
}

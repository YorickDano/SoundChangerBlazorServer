using System.Collections.Concurrent;
using System.Globalization;

namespace SoundChanger.Infrastructure.Persistence;

public sealed class SqliteSessionCutoffStore : ISessionCutoffStore
{
    private readonly SqliteDatabase _database;
    private readonly ConcurrentDictionary<string, DateTimeOffset?> _cache = new(StringComparer.Ordinal);

    public SqliteSessionCutoffStore(SqliteDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public async Task<bool> IsRevokedAsync(
        string userId,
        DateTimeOffset authTime,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        if (!_cache.TryGetValue(userId, out var cutoff))
        {
            cutoff = await ReadCutoffAsync(userId, cancellationToken).ConfigureAwait(false);
            // TryAdd avoids clobbering a concurrent RevokeAllAsync write with a stale SELECT.
            _cache.TryAdd(userId, cutoff);
            if (_cache.TryGetValue(userId, out var latest))
            {
                cutoff = latest;
            }
        }

        return cutoff is { } notBeforeUtc && authTime.ToUniversalTime() < notBeforeUtc;
    }

    public async Task RevokeAllAsync(
        string userId,
        DateTimeOffset notBeforeUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var cutoffUtc = notBeforeUtc.ToUniversalTime();
        var serialized = cutoffUtc.ToString("O", CultureInfo.InvariantCulture);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO UserSessionCutoffs (UserId, NotBeforeUtc)
            VALUES ($userId, $notBeforeUtc)
            ON CONFLICT(UserId) DO UPDATE SET
                NotBeforeUtc = CASE
                    WHEN excluded.NotBeforeUtc > UserSessionCutoffs.NotBeforeUtc
                    THEN excluded.NotBeforeUtc
                    ELSE UserSessionCutoffs.NotBeforeUtc
                END;
            """;
        command.Parameters.AddWithValue("$userId", userId);
        command.Parameters.AddWithValue("$notBeforeUtc", serialized);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        _cache.AddOrUpdate(
            userId,
            cutoffUtc,
            (_, existing) => existing is { } current && current > cutoffUtc ? current : cutoffUtc);
    }

    private async Task<DateTimeOffset?> ReadCutoffAsync(string userId, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT NotBeforeUtc FROM UserSessionCutoffs WHERE UserId = $userId;";
        command.Parameters.AddWithValue("$userId", userId);

        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string raw)
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }
}

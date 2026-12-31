using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Utils;

namespace SoundChanger.Infrastructure.Persistence;

public sealed class SqliteSessionCutoffStore : ISessionCutoffStore
{
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);
    private readonly SqliteDatabase _database;
    private readonly TimeProvider _clock;
    private readonly ILogger<SqliteSessionCutoffStore> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset?> _cache = new(StringComparer.Ordinal);

    public SqliteSessionCutoffStore(SqliteDatabase database, TimeProvider clock, ILogger<SqliteSessionCutoffStore> logger)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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

        if (cutoff > _clock.GetUtcNow() + MaxClockSkew)
        {
            _logger.LogWarning("Ignoring session cutoff over five minutes ahead of the clock for {UserSummary}.",
                LogRedaction.Summarize(userId));
            return false;
        }

        return authTime < cutoff;
    }

    public async Task RevokeAllAsync(
        string userId,
        DateTimeOffset notBeforeUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var cutoffUtc = notBeforeUtc.ToUniversalTime();
        var maxCutoff = _clock.GetUtcNow() + MaxClockSkew;
        var serialized = cutoffUtc.ToString("O", CultureInfo.InvariantCulture);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO UserSessionCutoffs (UserId, NotBeforeUtc)
            VALUES ($userId, $notBeforeUtc)
            ON CONFLICT(UserId) DO UPDATE SET
                NotBeforeUtc = CASE
                    WHEN excluded.NotBeforeUtc > UserSessionCutoffs.NotBeforeUtc
                        OR UserSessionCutoffs.NotBeforeUtc > $maxCutoff
                    THEN excluded.NotBeforeUtc
                    ELSE UserSessionCutoffs.NotBeforeUtc
                END
            RETURNING NotBeforeUtc;
            """;
        command.Parameters.AddWithValue("$userId", userId);
        command.Parameters.AddWithValue("$notBeforeUtc", serialized);
        command.Parameters.AddWithValue("$maxCutoff", maxCutoff.ToString("O", CultureInfo.InvariantCulture));
        var result = (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        var saved = DateTimeOffset.Parse(result, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        _cache.AddOrUpdate(
            userId,
            saved,
            (_, existing) => existing > saved && existing <= maxCutoff ? existing : saved);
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

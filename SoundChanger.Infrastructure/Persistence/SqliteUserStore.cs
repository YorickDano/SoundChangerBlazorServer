using System.Globalization;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.Persistence;

public sealed class SqliteUserStore : IUserStore
{
    private readonly SqliteDatabase _database;
    private readonly TimeProvider _timeProvider;

    public SqliteUserStore(
        SqliteDatabase database,
        TimeProvider? timeProvider = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task UpsertAsync(
        string userId,
        string? email,
        string? displayName,
        string? avatarUrl,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var nowIso = _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Users (UserId, Email, DisplayName, AvatarUrl, CreatedAtUtc, LastSeenAtUtc)
            VALUES ($userId, $email, $displayName, $avatarUrl, $now, $now)
            ON CONFLICT(UserId) DO UPDATE SET
                Email = COALESCE(excluded.Email, Users.Email),
                DisplayName = COALESCE(excluded.DisplayName, Users.DisplayName),
                AvatarUrl = COALESCE(excluded.AvatarUrl, Users.AvatarUrl),
                LastSeenAtUtc = excluded.LastSeenAtUtc;
            """;

        command.Parameters.AddWithValue("$userId", userId);
        command.Parameters.AddWithValue("$email", (object?)email ?? DBNull.Value);
        command.Parameters.AddWithValue("$displayName", (object?)displayName ?? DBNull.Value);
        command.Parameters.AddWithValue("$avatarUrl", (object?)avatarUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", nowIso);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<UserProfile?> GetAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT UserId, Email, DisplayName, AvatarUrl, CreatedAtUtc, LastSeenAtUtc
            FROM Users
            WHERE UserId = $userId;
            """;
        command.Parameters.AddWithValue("$userId", userId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new UserProfile(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            ParseTimestamp(reader.GetString(4)),
            ParseTimestamp(reader.GetString(5)));
    }

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;
}

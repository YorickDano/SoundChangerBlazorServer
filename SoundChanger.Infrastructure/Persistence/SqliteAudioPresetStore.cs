using System.Globalization;
using Microsoft.Data.Sqlite;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.Persistence;

/// <summary>
/// SQLite-backed per-user custom Studio preset store for signed-in accounts.
/// All queries are strictly scoped by <c>UserId</c>, and writes run inside
/// immediate transactions to enforce <see cref="AudioPreset.MaxUserPresets"/>.
/// </summary>
public sealed class SqliteAudioPresetStore : IAudioPresetStore
{
    private readonly SqliteDatabase _database;
    private readonly TimeProvider _timeProvider;

    public SqliteAudioPresetStore(SqliteDatabase database, TimeProvider? timeProvider = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<AudioPreset>> ListAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Name, Tempo, Pitch, Volume, BassGainDb, Quality
            FROM UserAudioPresets
            WHERE UserId = $userId
            ORDER BY UpdatedAtUtc DESC, Name ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$userId", userId);
        command.Parameters.AddWithValue("$limit", AudioPreset.MaxUserPresets);

        var presets = new List<AudioPreset>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var preset = AudioPreset.TryCreateFromUntrusted(
                id: reader.GetString(0),
                name: reader.GetString(1),
                tempo: reader.GetDouble(2),
                pitch: reader.GetDouble(3),
                volume: reader.GetDouble(4),
                bassGainDb: reader.GetDouble(5),
                quality: reader.GetDouble(6));

            if (preset is not null)
            {
                presets.Add(preset);
            }
        }

        return presets;
    }

    public async Task<AudioPreset> SaveAsync(
        string userId,
        string name,
        AudioEffectsSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(settings);

        if (!AudioPreset.TryNormalizeName(name, out var normalizedName, out var error))
        {
            throw new UserFacingException(error);
        }

        var normalizedSettings = settings.Normalized();
        var updatedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        string? existingId = null;
        var existingCount = 0;

        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT Id, Name FROM UserAudioPresets WHERE UserId = $userId;";
            select.Parameters.AddWithValue("$userId", userId);

            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingCount++;
                var rowId = reader.GetString(0);
                var rowName = reader.GetString(1);
                if (existingId is null && string.Equals(rowName, normalizedName, StringComparison.OrdinalIgnoreCase))
                {
                    existingId = rowId;
                }
            }
        }

        string id;
        if (existingId is not null)
        {
            id = existingId;
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE UserAudioPresets
                SET Name = $name,
                    Tempo = $tempo,
                    Pitch = $pitch,
                    Volume = $volume,
                    BassGainDb = $bassGainDb,
                    Quality = $quality,
                    UpdatedAtUtc = $updatedAtUtc
                WHERE UserId = $userId AND Id = $id;
                """;
            BindPresetParameters(update, userId, id, normalizedName, normalizedSettings, updatedAtUtc);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (existingCount >= AudioPreset.MaxUserPresets)
            {
                throw new UserFacingException(AudioPreset.MaxPresetsReachedMessage);
            }

            id = Guid.NewGuid().ToString("N");
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO UserAudioPresets
                    (UserId, Id, Name, Tempo, Pitch, Volume, BassGainDb, Quality, UpdatedAtUtc)
                VALUES
                    ($userId, $id, $name, $tempo, $pitch, $volume, $bassGainDb, $quality, $updatedAtUtc);
                """;
            BindPresetParameters(insert, userId, id, normalizedName, normalizedSettings, updatedAtUtc);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AudioPreset.FromSettings(id, normalizedName, normalizedSettings);
    }

    public async Task<bool> DeleteAsync(
        string userId,
        string presetId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        if (string.IsNullOrWhiteSpace(presetId))
        {
            return false;
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM UserAudioPresets
            WHERE UserId = $userId AND Id = $id;
            """;
        command.Parameters.AddWithValue("$userId", userId);
        command.Parameters.AddWithValue("$id", presetId.Trim());

        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return affected > 0;
    }

    private static void BindPresetParameters(
        SqliteCommand command,
        string userId,
        string id,
        string name,
        AudioEffectsSettings settings,
        string updatedAtUtc)
    {
        command.Parameters.AddWithValue("$userId", userId);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$tempo", settings.Tempo);
        command.Parameters.AddWithValue("$pitch", settings.Pitch);
        command.Parameters.AddWithValue("$volume", settings.Volume);
        command.Parameters.AddWithValue("$bassGainDb", settings.BassGainDb);
        command.Parameters.AddWithValue("$quality", settings.Quality);
        command.Parameters.AddWithValue("$updatedAtUtc", updatedAtUtc);
    }
}

using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Infrastructure.Persistence;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Per-user SQLite-backed cache for liked YouTube Music tracks (schema v4).
/// </summary>
public sealed class YoutubeTracksStore : IYoutubeTracksStore, IDisposable
{
    private readonly SqliteDatabase _database;
    private readonly bool _ownsDatabase;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<YoutubeTracksStore> _logger;

    public YoutubeTracksStore(
        SqliteDatabase database,
        TimeProvider? timeProvider = null,
        ILogger<YoutubeTracksStore>? logger = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _ownsDatabase = false;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<YoutubeTracksStore>.Instance;
    }

    public YoutubeTracksStore(
        string databasePath,
        ILogger<YoutubeTracksStore>? logger = null,
        TimeProvider? timeProvider = null)
        : this(new SqliteDatabase(databasePath), timeProvider, logger)
    {
        _ownsDatabase = true;
    }

    public async Task<SavedYoutubeTracks> LoadAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);

            var result = new SavedYoutubeTracks();

            await using (var stateCommand = connection.CreateCommand())
            {
                stateCommand.CommandText =
                    "SELECT NextPageToken FROM YoutubeCacheState WHERE UserId = $userId;";
                stateCommand.Parameters.AddWithValue("$userId", userId);

                result.NextPageToken = await stateCommand.ExecuteScalarAsync(cancellationToken)
                    .ConfigureAwait(false) as string;
            }

            await using var tracksCommand = connection.CreateCommand();
            tracksCommand.CommandText = """
                SELECT Id, Title, ChannelId, ChannelTitle, ThumbnailUrl, PublishedAt, CategoryId, DurationTicks, ViewCount
                FROM YoutubeTracks
                WHERE UserId = $userId
                ORDER BY Position;
                """;
            tracksCommand.Parameters.AddWithValue("$userId", userId);

            await using var reader = await tracksCommand.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Tracks.Add(new YoutubeTrack
                {
                    Id = reader.GetString(0),
                    Title = reader.GetString(1),
                    ChannelId = reader.IsDBNull(2) ? null : reader.GetString(2),
                    ChannelTitle = reader.GetString(3),
                    ThumbnailUrl = reader.IsDBNull(4) ? null : reader.GetString(4),
                    PublishedAt = ReadPublishedAt(reader.IsDBNull(5) ? null : reader.GetString(5)),
                    CategoryId = reader.IsDBNull(6) ? null : reader.GetString(6),
                    Duration = reader.IsDBNull(7) ? null : TimeSpan.FromTicks(reader.GetInt64(7)),
                    ViewCount = reader.IsDBNull(8) ? null : reader.GetInt64(8)
                });
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load the YouTube Music track cache for user '{UserId}'.", userId);
            return new SavedYoutubeTracks();
        }
    }

    public async Task SaveAsync(
        string userId,
        SavedYoutubeTracks tracks,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(tracks);

        tracks.Tracks ??= [];
        var nowIso = _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        await using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM YoutubeTracks WHERE UserId = $userId;";
            deleteCommand.Parameters.AddWithValue("$userId", userId);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var insertCommand = connection.CreateCommand())
        {
            insertCommand.Transaction = transaction;
            insertCommand.CommandText = """
                INSERT INTO YoutubeTracks
                    (UserId, Position, Id, Title, ChannelId, ChannelTitle, ThumbnailUrl, PublishedAt, CategoryId, DurationTicks, ViewCount)
                VALUES
                    ($userId, $position, $id, $title, $channelId, $channelTitle, $thumbnailUrl, $publishedAt, $categoryId, $durationTicks, $viewCount);
                """;

            var userIdParameter = insertCommand.Parameters.Add("$userId", SqliteType.Text);
            var positionParameter = insertCommand.Parameters.Add("$position", SqliteType.Integer);
            var idParameter = insertCommand.Parameters.Add("$id", SqliteType.Text);
            var titleParameter = insertCommand.Parameters.Add("$title", SqliteType.Text);
            var channelIdParameter = insertCommand.Parameters.Add("$channelId", SqliteType.Text);
            var channelParameter = insertCommand.Parameters.Add("$channelTitle", SqliteType.Text);
            var thumbnailParameter = insertCommand.Parameters.Add("$thumbnailUrl", SqliteType.Text);
            var publishedAtParameter = insertCommand.Parameters.Add("$publishedAt", SqliteType.Text);
            var categoryParameter = insertCommand.Parameters.Add("$categoryId", SqliteType.Text);
            var durationParameter = insertCommand.Parameters.Add("$durationTicks", SqliteType.Integer);
            var viewCountParameter = insertCommand.Parameters.Add("$viewCount", SqliteType.Integer);

            userIdParameter.Value = userId;
            var position = 0;

            foreach (var track in tracks.Tracks)
            {
                if (track is null)
                {
                    continue;
                }

                positionParameter.Value = position++;
                idParameter.Value = track.Id ?? string.Empty;
                titleParameter.Value = track.Title ?? string.Empty;
                channelIdParameter.Value = (object?)track.ChannelId ?? DBNull.Value;
                channelParameter.Value = track.ChannelTitle ?? string.Empty;
                thumbnailParameter.Value = (object?)track.ThumbnailUrl ?? DBNull.Value;
                publishedAtParameter.Value = track.PublishedAt is { } publishedAt
                    ? publishedAt.ToString("O", CultureInfo.InvariantCulture)
                    : DBNull.Value;
                categoryParameter.Value = (object?)track.CategoryId ?? DBNull.Value;
                durationParameter.Value = track.Duration is { } duration
                    ? duration.Ticks
                    : DBNull.Value;
                viewCountParameter.Value = (object?)track.ViewCount ?? DBNull.Value;

                await insertCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using (var stateCommand = connection.CreateCommand())
        {
            stateCommand.Transaction = transaction;
            stateCommand.CommandText = """
                INSERT INTO YoutubeCacheState (UserId, NextPageToken, UpdatedAtUtc)
                VALUES ($userId, $nextPageToken, $updatedAtUtc)
                ON CONFLICT(UserId) DO UPDATE SET
                    NextPageToken = excluded.NextPageToken,
                    UpdatedAtUtc = excluded.UpdatedAtUtc;
                """;
            stateCommand.Parameters.AddWithValue("$userId", userId);
            stateCommand.Parameters.AddWithValue("$nextPageToken", (object?)tracks.NextPageToken ?? DBNull.Value);
            stateCommand.Parameters.AddWithValue("$updatedAtUtc", nowIso);

            await stateCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        await using (var deleteTracks = connection.CreateCommand())
        {
            deleteTracks.Transaction = transaction;
            deleteTracks.CommandText = "DELETE FROM YoutubeTracks WHERE UserId = $userId;";
            deleteTracks.Parameters.AddWithValue("$userId", userId);
            await deleteTracks.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var deleteState = connection.CreateCommand())
        {
            deleteState.Transaction = transaction;
            deleteState.CommandText = "DELETE FROM YoutubeCacheState WHERE UserId = $userId;";
            deleteState.Parameters.AddWithValue("$userId", userId);
            await deleteState.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_ownsDatabase)
        {
            _database.Dispose();
        }
    }

    private static DateTime? ReadPublishedAt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed
            : null;
    }
}

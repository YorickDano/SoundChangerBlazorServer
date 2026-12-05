using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// SQLite-backed cache for the user's liked YouTube Music tracks.
/// SQLite is a good fit here: it is embedded, transactional, survives process
/// restarts and does not require a database server or an ORM.
/// </summary>
public sealed class YoutubeTracksStore : IYoutubeTracksStore, IDisposable
{
    private const int CurrentSchemaVersion = 3;

    private static readonly JsonSerializerOptions LegacyJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _databasePath;
    private readonly ILogger<YoutubeTracksStore> _logger;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);

    private bool _initialized;

    public YoutubeTracksStore(
        string databasePath,
        ILogger<YoutubeTracksStore>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        _databasePath = Path.GetFullPath(databasePath);
        _logger = logger ?? NullLogger<YoutubeTracksStore>.Instance;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString();
    }

    public async Task<SavedYoutubeTracks> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

            await using var connection = await OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);

            var result = new SavedYoutubeTracks();

            await using (var stateCommand = connection.CreateCommand())
            {
                stateCommand.CommandText =
                    "SELECT NextPageToken FROM YoutubeCacheState WHERE Id = 1;";

                result.NextPageToken = await stateCommand.ExecuteScalarAsync(cancellationToken)
                    .ConfigureAwait(false) as string;
            }

            await using var tracksCommand = connection.CreateCommand();
            tracksCommand.CommandText = """
                SELECT Id, Title, ChannelId, ChannelTitle, ThumbnailUrl, PublishedAt, CategoryId, DurationTicks, ViewCount
                FROM YoutubeTracks
                ORDER BY Position;
                """;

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
            // A corrupted or temporarily unavailable cache must not prevent
            // the YouTube Music page from loading.
            _logger.LogWarning(ex, "Could not load the YouTube Music track cache.");
            return new SavedYoutubeTracks();
        }
    }

    public async Task SaveAsync(
        SavedYoutubeTracks tracks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tracks);

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        await ReplaceTracksAsync(connection, (SqliteTransaction)transaction, tracks, cancellationToken)
            .ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _initializationLock.Dispose();

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initializationLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_initialized)
            {
                return;
            }

            var directory = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var connection = await OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);

            await EnableWalAsync(connection, cancellationToken).ConfigureAwait(false);
            await CreateSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            await MigrateLegacyJsonAsync(connection, cancellationToken).ConfigureAwait(false);

            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return connection;
    }

    private static async Task EnableWalAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        // WAL is a persistent database setting, so it only needs to be applied
        // once instead of on every connection (where it could hit a writer).
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL;";
        await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task CreateSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        long version;
        await using (var versionCommand = connection.CreateCommand())
        {
            versionCommand.CommandText = "PRAGMA user_version;";
            version = Convert.ToInt64(
                await versionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);

            if (version > CurrentSchemaVersion)
            {
                throw new InvalidOperationException(
                    $"The YouTube cache uses schema version {version}, but this application only supports version {CurrentSchemaVersion}.");
            }

            if (version == CurrentSchemaVersion)
            {
                return;
            }
        }

        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        if (version == 0)
        {
            await ExecuteNonQueryAsync(connection, transaction, """
                CREATE TABLE IF NOT EXISTS YoutubeTracks
                (
                    Position INTEGER NOT NULL PRIMARY KEY,
                    Id TEXT NOT NULL,
                    Title TEXT NOT NULL,
                    ChannelId TEXT NULL,
                    ChannelTitle TEXT NOT NULL,
                    ThumbnailUrl TEXT NULL,
                    PublishedAt TEXT NULL,
                    CategoryId TEXT NULL,
                    DurationTicks INTEGER NULL,
                    ViewCount INTEGER NULL
                );

                CREATE TABLE IF NOT EXISTS YoutubeCacheState
                (
                    Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
                    NextPageToken TEXT NULL
                );
                """, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (version == 1)
            {
                // Old v1 cached tracks cannot be trusted to be music-only (they
                // were cached before the client-side category filter existed), so
                // clear them on upgrade and re-fetch with the filter applied.
                await ExecuteNonQueryAsync(connection, transaction, """
                    ALTER TABLE YoutubeTracks ADD COLUMN CategoryId TEXT NULL;
                    DELETE FROM YoutubeTracks;
                    """, cancellationToken).ConfigureAwait(false);
            }

            if (version < 3)
            {
                await ExecuteNonQueryAsync(connection, transaction, """
                    ALTER TABLE YoutubeTracks ADD COLUMN ChannelId TEXT NULL;
                    ALTER TABLE YoutubeTracks ADD COLUMN DurationTicks INTEGER NULL;
                    ALTER TABLE YoutubeTracks ADD COLUMN ViewCount INTEGER NULL;
                    """, cancellationToken).ConfigureAwait(false);
            }
        }

        await ExecuteNonQueryAsync(
            connection,
            transaction,
            $"PRAGMA user_version = {CurrentSchemaVersion};",
            cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Older builds stored the cache as JSON next to the database. Import it
    /// once when the database is empty, then remove the legacy file. An
    /// existing database always wins; invalid legacy files are left in place
    /// so the user can inspect or recover them.
    /// </summary>
    private async Task MigrateLegacyJsonAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_databasePath);

        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        var legacyPath = Path.Combine(directory, "youtube-tracks.json");

        if (!File.Exists(legacyPath))
        {
            return;
        }

        SavedYoutubeTracks? legacy;

        try
        {
            var json = await File.ReadAllTextAsync(legacyPath, cancellationToken)
                .ConfigureAwait(false);

            legacy = JsonSerializer.Deserialize<SavedYoutubeTracks>(json, LegacyJsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Could not migrate the legacy YouTube Music cache: invalid JSON.");
            return;
        }

        if (legacy is null)
        {
            return;
        }

        if (!await HasDataAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            await ReplaceTracksAsync(
                connection,
                (SqliteTransaction)transaction,
                legacy,
                cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            File.Delete(legacyPath);
            _logger.LogInformation("Migrated the legacy YouTube Music cache into SQLite.");
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Could not remove the legacy YouTube Music cache file.");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Could not remove the legacy YouTube Music cache file.");
        }
    }

    private static async Task<bool> HasDataAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM YoutubeTracks)
                OR EXISTS(SELECT 1 FROM YoutubeCacheState);
            """;

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        return Convert.ToInt64(result, CultureInfo.InvariantCulture) > 0;
    }

    private static async Task ReplaceTracksAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SavedYoutubeTracks tracks,
        CancellationToken cancellationToken)
    {
        tracks.Tracks ??= new List<YoutubeTrack>();

        await using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM YoutubeTracks;";
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var insertCommand = connection.CreateCommand())
        {
            insertCommand.Transaction = transaction;
            insertCommand.CommandText = """
                INSERT INTO YoutubeTracks
                    (Position, Id, Title, ChannelId, ChannelTitle, ThumbnailUrl, PublishedAt, CategoryId, DurationTicks, ViewCount)
                VALUES
                    ($position, $id, $title, $channelId, $channelTitle, $thumbnailUrl, $publishedAt, $categoryId, $durationTicks, $viewCount);
                """;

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

        await using var stateCommand = connection.CreateCommand();
        stateCommand.Transaction = transaction;
        stateCommand.CommandText = """
            INSERT INTO YoutubeCacheState (Id, NextPageToken)
            VALUES (1, $nextPageToken)
            ON CONFLICT(Id) DO UPDATE SET NextPageToken = excluded.NextPageToken;
            """;
        stateCommand.Parameters.AddWithValue(
            "$nextPageToken",
            (object?)tracks.NextPageToken ?? DBNull.Value);

        await stateCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
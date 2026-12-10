using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SoundChanger.Infrastructure.Persistence;

/// <summary>
/// Shared SQLite WAL database initializer and schema manager (v4) backing
/// user profiles, encrypted Google OAuth tokens, and per-user YouTube Music caches.
/// </summary>
public sealed class SqliteDatabase : IDisposable
{
    public const int CurrentSchemaVersion = 4;

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly ILogger<SqliteDatabase> _logger;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);

    private volatile bool _initialized;

    public SqliteDatabase(
        string databasePath,
        ILogger<SqliteDatabase>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        _databasePath = Path.GetFullPath(databasePath);
        _logger = logger ?? NullLogger<SqliteDatabase>.Instance;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString();
    }

    public string DatabasePath => _databasePath;

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await OpenRawConnectionAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken = default)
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

            await using var connection = await OpenRawConnectionAsync(cancellationToken).ConfigureAwait(false);
            await EnableWalAsync(connection, cancellationToken).ConfigureAwait(false);
            await MigrateSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            LogLegacyJsonNoticeIfPresent();

            _initialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }

    public void Dispose() => _initializationLock.Dispose();

    private async Task<SqliteConnection> OpenRawConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return connection;
    }

    private static async Task EnableWalAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL;";
        await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task MigrateSchemaAsync(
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
        }

        if (version > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"The database uses schema version {version}, but this application only supports version {CurrentSchemaVersion}.");
        }

        if (version == CurrentSchemaVersion)
        {
            return;
        }

        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        if (version < CurrentSchemaVersion)
        {
            // Existing single-user rows (including pre-versioned user_version = 0 tables)
            // have no UserId owner. Drop them rather than attributing them to the first user.
            if (version > 0)
            {
                _logger.LogInformation(
                    "Migrating SQLite cache schema from v{OldVersion} to v{NewVersion}; dropping unowned single-user cache tables.",
                    version,
                    CurrentSchemaVersion);
            }

            await ExecuteNonQueryAsync(connection, transaction, """
                DROP TABLE IF EXISTS YoutubeTracks;
                DROP TABLE IF EXISTS YoutubeCacheState;
                """, cancellationToken).ConfigureAwait(false);
        }

        await ExecuteNonQueryAsync(connection, transaction, """
            CREATE TABLE IF NOT EXISTS Users
            (
                UserId        TEXT NOT NULL PRIMARY KEY,
                Email         TEXT NULL,
                DisplayName   TEXT NULL,
                AvatarUrl     TEXT NULL,
                CreatedAtUtc  TEXT NOT NULL,
                LastSeenAtUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS UserOAuthTokens
            (
                UserId                TEXT NOT NULL PRIMARY KEY,
                EncryptedAccessToken  TEXT NULL,
                EncryptedRefreshToken TEXT NULL,
                ExpiresAtUtc          TEXT NOT NULL,
                Scopes                TEXT NULL,
                UpdatedAtUtc          TEXT NOT NULL,
                FOREIGN KEY (UserId) REFERENCES Users(UserId) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS YoutubeTracks
            (
                UserId        TEXT    NOT NULL,
                Position      INTEGER NOT NULL,
                Id            TEXT    NOT NULL,
                Title         TEXT    NOT NULL,
                ChannelId     TEXT    NULL,
                ChannelTitle  TEXT    NOT NULL,
                ThumbnailUrl  TEXT    NULL,
                PublishedAt   TEXT    NULL,
                CategoryId    TEXT    NULL,
                DurationTicks INTEGER NULL,
                ViewCount     INTEGER NULL,
                PRIMARY KEY (UserId, Position)
            );

            CREATE INDEX IF NOT EXISTS IX_YoutubeTracks_UserId_Id
                ON YoutubeTracks (UserId, Id);

            CREATE TABLE IF NOT EXISTS YoutubeCacheState
            (
                UserId        TEXT NOT NULL PRIMARY KEY,
                NextPageToken TEXT NULL,
                UpdatedAtUtc  TEXT NOT NULL
            );
            """, cancellationToken).ConfigureAwait(false);

        await ExecuteNonQueryAsync(
            connection,
            transaction,
            $"PRAGMA user_version = {CurrentSchemaVersion};",
            cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void LogLegacyJsonNoticeIfPresent()
    {
        var directory = Path.GetDirectoryName(_databasePath);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        var legacyPath = Path.Combine(directory, "youtube-tracks.json");
        if (File.Exists(legacyPath))
        {
            _logger.LogInformation(
                "Ignored legacy single-user cache file '{LegacyPath}' because it cannot be attributed to a user in multi-user mode.",
                legacyPath);
        }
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
}

using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace SoundChanger.Infrastructure.Persistence;

/// <summary>
/// Shared SQLite WAL database initializer and schema manager (v8) backing
/// encrypted Google OAuth tokens, session cutoffs, and user audio presets.
/// </summary>
public sealed class SqliteDatabase : IDisposable
{
    public const int CurrentSchemaVersion = 8;

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly ILogger<SqliteDatabase> _logger;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);

    private volatile bool _initialized;

    public SqliteDatabase(
        string databasePath,
        ILogger<SqliteDatabase> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        _databasePath = Path.GetFullPath(databasePath);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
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
        // Fast path without acquiring a write lock when the database is already current.
        var version = await ReadUserVersionAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
        ThrowIfNewerVersion(version);
        if (version == CurrentSchemaVersion)
        {
            return;
        }

        // Default deferred: false issues BEGIN IMMEDIATE to serialize concurrent process startups.
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        // Re-read inside the write lock in case another process completed the migration first.
        version = await ReadUserVersionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        ThrowIfNewerVersion(version);
        if (version == CurrentSchemaVersion)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (version < 4)
        {
            // Existing single-user rows (including pre-versioned user_version = 0 tables)
            // have no UserId owner. Drop them rather than attributing them to the first user.
            if (version > 0)
            {
                _logger.LogInformation(
                    "Migrating SQLite database schema from v{OldVersion} to v{NewVersion}; dropping unowned single-user tables.",
                    version,
                    CurrentSchemaVersion);
            }

            await ExecuteNonQueryAsync(connection, transaction, """
                DROP TABLE IF EXISTS YoutubeTracks;
                DROP TABLE IF EXISTS YoutubeCacheState;
                DROP TABLE IF EXISTS UserOAuthTokens;
                DROP TABLE IF EXISTS Users;
                """, cancellationToken).ConfigureAwait(false);
        }
        else if (version == 4)
        {
            // Non-destructive v4 -> v7 migration: recreate UserOAuthTokens without the legacy
            // Users foreign key before dropping Users so tokens survive cleanly.
            _logger.LogInformation(
                "Migrating SQLite database schema from v4 to v{NewVersion}; removing unused Users table while preserving OAuth tokens.",
                CurrentSchemaVersion);

            await ExecuteNonQueryAsync(connection, transaction, """
                CREATE TABLE UserOAuthTokens_v5
                (
                    UserId                TEXT NOT NULL PRIMARY KEY,
                    EncryptedAccessToken  TEXT NULL,
                    EncryptedRefreshToken TEXT NULL,
                    ExpiresAtUtc          TEXT NOT NULL,
                    Scopes                TEXT NULL,
                    UpdatedAtUtc          TEXT NOT NULL
                );

                INSERT INTO UserOAuthTokens_v5
                    (UserId, EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc, Scopes, UpdatedAtUtc)
                SELECT
                    UserId, EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc, Scopes, UpdatedAtUtc
                FROM UserOAuthTokens;

                DROP TABLE UserOAuthTokens;
                ALTER TABLE UserOAuthTokens_v5 RENAME TO UserOAuthTokens;
                DROP TABLE IF EXISTS Users;
                """, cancellationToken).ConfigureAwait(false);
        }

        await ExecuteNonQueryAsync(connection, transaction, """
            DROP TABLE IF EXISTS YoutubeTracks;
            DROP TABLE IF EXISTS YoutubeCacheState;

            CREATE TABLE IF NOT EXISTS UserOAuthTokens
            (
                UserId                TEXT NOT NULL PRIMARY KEY,
                EncryptedAccessToken  TEXT NULL,
                EncryptedRefreshToken TEXT NULL,
                ExpiresAtUtc          TEXT NOT NULL,
                Scopes                TEXT NULL,
                UpdatedAtUtc          TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS UserSessionCutoffs
            (
                UserId       TEXT NOT NULL PRIMARY KEY,
                NotBeforeUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS UserAudioPresets
            (
                UserId       TEXT NOT NULL,
                Id           TEXT NOT NULL,
                Name         TEXT NOT NULL,
                Tempo        REAL NOT NULL,
                Pitch        REAL NOT NULL,
                Volume       REAL NOT NULL,
                BassGainDb   REAL NOT NULL,
                Quality      REAL NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                PRIMARY KEY (UserId, Id)
            );

            CREATE INDEX IF NOT EXISTS IX_UserAudioPresets_UserId_Updated
                ON UserAudioPresets (UserId, UpdatedAtUtc DESC);
            """, cancellationToken).ConfigureAwait(false);

        await ExecuteNonQueryAsync(
            connection,
            transaction,
            $"PRAGMA user_version = {CurrentSchemaVersion};",
            cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> ReadUserVersionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    private static void ThrowIfNewerVersion(long version)
    {
        if (version > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"The database uses schema version {version}, but this application only supports version {CurrentSchemaVersion}.");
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

using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;

namespace SoundChanger.Tests.Testing.Fixtures;

/// <summary>
/// Manages an isolated SQLite database file for persistence and migration tests,
/// clearing only its own connection pool on disposal.
/// </summary>
internal sealed class TestSqliteDatabase : IDisposable
{
    private readonly TestDirectory? _ownedDirectory;
    private readonly DisposableBag _disposables = new();
    private SqliteDatabase? _database;

    public TestSqliteDatabase(string fileName = "test.db")
    {
        _ownedDirectory = new TestDirectory();
        Directory = _ownedDirectory;
        DatabasePath = _ownedDirectory.GetFilePath(fileName);
    }

    public TestSqliteDatabase(TestDirectory directory, string fileName = "test.db")
    {
        Directory = directory ?? throw new ArgumentNullException(nameof(directory));
        DatabasePath = directory.GetFilePath(fileName);
    }

    public TestDirectory Directory { get; }

    public string DatabasePath { get; }

    public string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = DatabasePath
    }.ToString();

    public SqliteDatabase Database => _database ??= Track(new SqliteDatabase(DatabasePath, NullLogger<SqliteDatabase>.Instance));

    public SqliteDatabase Reopen() => Track(new SqliteDatabase(DatabasePath, NullLogger<SqliteDatabase>.Instance));

    public SqliteOAuthTokenStore CreateOAuthTokenStore(
        IDataProtectionProvider? dataProtection = null,
        TimeProvider? clock = null) =>
        new(
            Database,
            dataProtection ?? new EphemeralDataProtectionProvider(),
            clock ?? TimeProvider.System,
            NullLogger<SqliteOAuthTokenStore>.Instance);

    public SqliteSessionCutoffStore CreateSessionCutoffStore(TimeProvider? clock = null, SqliteDatabase? database = null) =>
        new(database ?? Database, clock ?? TimeProvider.System, NullLogger<SqliteSessionCutoffStore>.Instance);

    public SqliteAudioPresetStore CreateAudioPresetStore(TimeProvider? clock = null) =>
        new(Database, clock ?? TimeProvider.System);

    public async Task ExecuteSqlAsync(string sql, CancellationToken cancellationToken = default)
    {
        var parent = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(parent))
        {
            System.IO.Directory.CreateDirectory(parent);
        }

        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> GetUserVersionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<long> CountTablesAsync(CancellationToken cancellationToken = default, params string[] names)
    {
        var quoted = string.Join(", ", names.Select(name => $"'{name}'"));
        await using var connection = await Database.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ({quoted});";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public void Dispose()
    {
        _disposables.Dispose();
        ClearPool(DatabasePath);
        _ownedDirectory?.Dispose();
    }

    public static void ClearPool(string databasePath)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
            using var poolKey = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(poolKey);
        }
        catch (SqliteException)
        {
            // Best-effort pool cleanup for intentionally corrupt test databases.
        }
    }

    private T Track<T>(T disposable) where T : IDisposable => _disposables.Track(disposable);
}

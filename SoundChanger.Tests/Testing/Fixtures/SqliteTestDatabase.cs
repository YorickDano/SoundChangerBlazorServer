using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Persistence;
using SoundChanger.Infrastructure.YouTube;

namespace SoundChanger.Tests.Testing.Fixtures;

/// <summary>
/// Manages an isolated SQLite database file for persistence and migration tests,
/// clearing only its own connection pool on disposal.
/// </summary>
internal sealed class SqliteTestDatabase : IDisposable
{
    private readonly TestDirectory? _ownedDirectory;
    private readonly DisposableBag _disposables = new();
    private SqliteDatabase? _database;

    public SqliteTestDatabase(string fileName = "test.db")
    {
        _ownedDirectory = new TestDirectory();
        Directory = _ownedDirectory;
        DatabasePath = _ownedDirectory.File(fileName);
    }

    public SqliteTestDatabase(TestDirectory directory, string fileName = "test.db")
    {
        Directory = directory ?? throw new ArgumentNullException(nameof(directory));
        DatabasePath = directory.File(fileName);
    }

    public TestDirectory Directory { get; }

    public string DatabasePath { get; }

    public string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = DatabasePath
    }.ToString();

    public SqliteDatabase Database => _database ??= Track(new SqliteDatabase(DatabasePath));

    public SqliteDatabase Reopen() => Track(new SqliteDatabase(DatabasePath));

    public SqliteUserStore CreateUserStore(TimeProvider? clock = null) =>
        new(Database, clock);

    public SqliteTokenStorageService CreateTokenStorage(
        IDataProtectionProvider? dataProtection = null,
        IMemoryCache? cache = null) =>
        new(Database, dataProtection ?? new EphemeralDataProtectionProvider(), cache);

    public YoutubeTracksStore CreateTracksStore() =>
        Track(new YoutubeTracksStore(DatabasePath));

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

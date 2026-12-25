using SoundChanger.Infrastructure.Persistence;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Runs SQLite initialization and schema migrations during host startup so corrupt
/// database files or missing permissions fail fast instead of on the first user request.
/// </summary>
internal sealed class SqliteDatabaseInitializer(SqliteDatabase database) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        database.EnsureInitializedAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

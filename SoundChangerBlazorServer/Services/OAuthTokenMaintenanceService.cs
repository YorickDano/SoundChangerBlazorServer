using SoundChanger.Infrastructure.OAuth;

namespace SoundChangerBlazorServer.Services;

public sealed class OAuthTokenMaintenanceService(
    SqliteOAuthTokenStore store,
    TimeProvider clock,
    ILogger<OAuthTokenMaintenanceService> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Finish the upgrade before serving requests. Normal reads only accept per-user protection.
        var (migrated, undecryptable) = await store.MigrateLegacyProtectionAsync(cancellationToken);
        logger.LogInformation("OAuth token migration completed. Migrated {Count} rows.", migrated);
        if (undecryptable > 0)
        {
            logger.LogError(
                "{Count} OAuth token rows cannot be decrypted. Check the Data Protection key ring and application name.",
                undecryptable);
        }

        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var removed = await store.PurgeStaleAsync(clock.GetUtcNow().AddDays(-180), stoppingToken);
                if (removed > 0)
                {
                    logger.LogInformation("Removed {Count} stale OAuth token rows.", removed);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "OAuth token cleanup failed. Will retry tomorrow.");
            }
        }
    }
}

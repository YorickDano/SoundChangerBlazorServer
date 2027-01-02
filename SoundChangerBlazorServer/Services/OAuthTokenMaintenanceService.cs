using SoundChanger.Infrastructure.OAuth;

namespace SoundChangerBlazorServer.Services;

public sealed class OAuthTokenMaintenanceService(
    SqliteOAuthTokenStore store,
    TimeProvider clock,
    ILogger<OAuthTokenMaintenanceService> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await PurgeStaleAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await PurgeStaleAsync(stoppingToken);
        }
    }

    private async Task PurgeStaleAsync(CancellationToken cancellationToken)
    {
        try
        {
            var removed = await store.PurgeStaleAsync(clock.GetUtcNow().AddDays(-180), cancellationToken);
            if (removed > 0)
            {
                logger.LogInformation("Removed {Count} stale OAuth token rows.", removed);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError("OAuth token cleanup failed ({ErrorType}). Will retry tomorrow.", ex.GetType().Name);
        }
    }
}

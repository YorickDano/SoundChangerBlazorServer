using SoundChanger.Core.Jobs;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Hosts <see cref="AudioJobQueue"/> inside the ASP.NET Core generic host lifecycle
/// so enqueued audio jobs run outside Blazor circuits and drain cleanly on shutdown.
/// </summary>
public sealed class AudioJobWorker(
    AudioJobQueue queue,
    ILogger<AudioJobWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await queue.RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "AudioJobWorker terminated unexpectedly.");
            throw;
        }
    }
}

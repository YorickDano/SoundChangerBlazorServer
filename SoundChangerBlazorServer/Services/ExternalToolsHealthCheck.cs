using Microsoft.Extensions.Diagnostics.HealthChecks;
using SoundChanger.Infrastructure.Options;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Tracks availability of external media tools (<c>ffmpeg</c>, <c>ffprobe</c>, <c>yt-dlp</c>)
/// with single-flight background refreshes at most once every 5 minutes so anonymous
/// <c>/health</c> requests never spawn subprocesses.
/// </summary>
public sealed class ExternalToolsStatus
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    private readonly ExternalToolsOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ExternalToolsStartupCheck.AsyncToolProbe _probe;
    private readonly ILogger<ExternalToolsStatus> _logger;
    private int _refreshing;
    private long _lastCheckedUtcTicks = long.MinValue;
    private IReadOnlyList<string> _missingTools = [];

    public ExternalToolsStatus(
        ExternalToolsOptions options,
        TimeProvider timeProvider,
        ILogger<ExternalToolsStatus> logger)
        : this(options, timeProvider, ExternalToolsStartupCheck.ProbeExecutableAsync, logger)
    {
    }

    internal ExternalToolsStatus(
        ExternalToolsOptions options,
        TimeProvider timeProvider,
        ExternalToolsStartupCheck.AsyncToolProbe probe,
        ILogger<ExternalToolsStatus> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsHealthy => Volatile.Read(ref _missingTools).Count == 0;

    internal void SetMissingTools(IReadOnlyList<string> missingTools)
    {
        ArgumentNullException.ThrowIfNull(missingTools);
        Volatile.Write(ref _missingTools, missingTools);
        Interlocked.Exchange(ref _lastCheckedUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
    }

    public void TriggerRefreshIfStale(CancellationToken stoppingToken = default)
    {
        var lastTicks = Interlocked.Read(ref _lastCheckedUtcTicks);
        var now = _timeProvider.GetUtcNow();
        if (lastTicks != long.MinValue && now.UtcTicks - lastTicks < RefreshInterval.Ticks)
        {
            return;
        }

        if (Interlocked.Exchange(ref _refreshing, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var missing = await ExternalToolsStartupCheck.CheckAsync(
                    _options,
                    _logger,
                    ExternalToolsStartupCheck.DefaultProbeTimeout,
                    _probe,
                    stoppingToken).ConfigureAwait(false);
                SetMissingTools(missing);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "External tools probe failed unexpectedly.");
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        }, CancellationToken.None);
    }
}

internal sealed class ExternalToolsHealthCheck(ExternalToolsStatus status) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        status.TriggerRefreshIfStale();
        return Task.FromResult(status.IsHealthy
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Degraded());
    }
}

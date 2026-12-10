using Microsoft.Extensions.Options;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;

namespace SoundChangerBlazorServer.Services;

public sealed class WorkspaceIdleCleanupService : BackgroundService
{
    private readonly IUserWorkspaceManager _workspaceManager;
    private readonly WorkspaceOptions _workspaceOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WorkspaceIdleCleanupService> _logger;

    public WorkspaceIdleCleanupService(
        IUserWorkspaceManager workspaceManager,
        IOptions<WorkspaceOptions> workspaceOptions,
        TimeProvider? timeProvider = null,
        ILogger<WorkspaceIdleCleanupService>? logger = null)
    {
        _workspaceManager = workspaceManager ?? throw new ArgumentNullException(nameof(workspaceManager));
        _workspaceOptions = workspaceOptions?.Value ?? throw new ArgumentNullException(nameof(workspaceOptions));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkspaceIdleCleanupService>.Instance;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_workspaceOptions.CleanupInterval, _timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await RunCleanupPassAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    public async Task RunCleanupPassAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var evicted = await _workspaceManager.EvictIdleWorkspacesAsync(
                _workspaceOptions.GuestIdleTimeout,
                _workspaceOptions.UserIdleTimeout,
                cancellationToken).ConfigureAwait(false);

            var orphaned = await _workspaceManager.SweepOrphanedDirectoriesAsync(
                _workspaceOptions.GuestIdleTimeout,
                cancellationToken).ConfigureAwait(false);

            if (evicted > 0 || orphaned > 0)
            {
                _logger.LogInformation(
                    "Workspace cleanup removed {EvictedCount} idle workspace(s) and {OrphanedCount} orphaned directory(ies).",
                    evicted,
                    orphaned);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Workspace idle cleanup pass failed.");
        }
    }
}

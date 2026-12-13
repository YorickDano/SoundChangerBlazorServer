using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services.Interfaces;

namespace SoundChangerBlazorServer.Services;

public readonly record struct StorageCleanupSummary(
    int InactiveWorkspacesRemoved,
    int OrphanedDirectoriesRemoved,
    int UnusedFilesRemoved,
    int ExpiredTempFilesRemoved,
    long BytesFreed);

/// <summary>
/// Periodically removes inactive workspaces, orphaned workspace directories,
/// stale unused files inside active workspaces, and expired temp WAV files.
/// </summary>
public sealed class StorageCleanupWorker : BackgroundService
{
    private readonly IUserWorkspaceManager _workspaceManager;
    private readonly IAudioCleaner _audioCleaner;
    private readonly WorkspaceOptions _workspaceOptions;
    private readonly AudioLimitsOptions _limits;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<StorageCleanupWorker> _logger;

    public StorageCleanupWorker(
        IUserWorkspaceManager workspaceManager,
        IAudioCleaner audioCleaner,
        IOptions<WorkspaceOptions> workspaceOptions,
        AudioLimitsOptions limits,
        TimeProvider? timeProvider = null,
        ILogger<StorageCleanupWorker>? logger = null)
    {
        _workspaceManager = workspaceManager ?? throw new ArgumentNullException(nameof(workspaceManager));
        _audioCleaner = audioCleaner ?? throw new ArgumentNullException(nameof(audioCleaner));
        _workspaceOptions = workspaceOptions?.Value ?? throw new ArgumentNullException(nameof(workspaceOptions));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<StorageCleanupWorker>.Instance;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_limits.StorageCleanupInterval, _timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await RunCleanupAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    public async Task<StorageCleanupSummary> RunCleanupAsync(CancellationToken cancellationToken = default)
    {
        var inactiveWorkspaces = 0;
        var orphanedDirectories = 0;
        FileCleanupResult unusedFiles = default;
        FileCleanupResult expiredTempFiles = default;

        try
        {
            inactiveWorkspaces = await _workspaceManager.RemoveInactiveWorkspacesAsync(
                _workspaceOptions.GuestIdleTimeout,
                _workspaceOptions.UserIdleTimeout,
                cancellationToken).ConfigureAwait(false);

            orphanedDirectories = await _workspaceManager.DeleteOrphanedDirectoriesAsync(
                _workspaceOptions.GuestIdleTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return default;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Inactive workspace cleanup pass failed.");
        }

        try
        {
            unusedFiles = await _workspaceManager.DeleteUnusedFilesAsync(
                _limits.UnreferencedFileTtl,
                cancellationToken).ConfigureAwait(false);

            expiredTempFiles = _audioCleaner.DeleteExpiredTempFiles(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return default;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unused audio file cleanup pass failed.");
        }

        var summary = new StorageCleanupSummary(
            inactiveWorkspaces,
            orphanedDirectories,
            unusedFiles.FilesRemoved,
            expiredTempFiles.FilesRemoved,
            unusedFiles.BytesFreed + expiredTempFiles.BytesFreed);

        if (summary.InactiveWorkspacesRemoved > 0
            || summary.OrphanedDirectoriesRemoved > 0
            || summary.UnusedFilesRemoved > 0
            || summary.ExpiredTempFilesRemoved > 0)
        {
            _logger.LogInformation(
                "StorageCleanupWorker removed {InactiveWorkspaces} inactive workspace(s), {OrphanedDirectories} orphaned directory(ies), {UnusedFiles} unused file(s), and {TempFiles} expired temp WAV file(s), freeing {Megabytes:F2} MB.",
                summary.InactiveWorkspacesRemoved,
                summary.OrphanedDirectoriesRemoved,
                summary.UnusedFilesRemoved,
                summary.ExpiredTempFilesRemoved,
                summary.BytesFreed / 1024.0 / 1024.0);
        }

        return summary;
    }
}

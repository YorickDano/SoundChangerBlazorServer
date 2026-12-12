using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Periodically sweeps stale unreferenced files inside active workspaces and
/// delegates orphaned temp WAV cleanup to <see cref="TempAudioFileSweeper"/>.
/// </summary>
public sealed class StorageJanitor : BackgroundService
{
    private readonly IUserWorkspaceManager _workspaceManager;
    private readonly TempAudioFileSweeper _tempSweeper;
    private readonly AudioLimitsOptions _limits;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<StorageJanitor> _logger;

    public StorageJanitor(
        IUserWorkspaceManager workspaceManager,
        TempAudioFileSweeper tempSweeper,
        AudioLimitsOptions limits,
        TimeProvider? timeProvider = null,
        ILogger<StorageJanitor>? logger = null)
    {
        _workspaceManager = workspaceManager ?? throw new ArgumentNullException(nameof(workspaceManager));
        _tempSweeper = tempSweeper ?? throw new ArgumentNullException(nameof(tempSweeper));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<StorageJanitor>.Instance;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_limits.JanitorInterval, _timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await RunSweepAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    public async Task<WorkspaceSweepResult> RunSweepAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var workspaceSwept = await _workspaceManager
                .SweepUnreferencedFilesAsync(_limits.UnreferencedFileTtl, cancellationToken)
                .ConfigureAwait(false);

            var tempSwept = _tempSweeper.SweepOrphanedTempWavs();

            var totalFiles = workspaceSwept.FilesRemoved + tempSwept.FilesRemoved;
            var totalBytes = workspaceSwept.BytesFreed + tempSwept.BytesFreed;

            if (totalFiles > 0)
            {
                _logger.LogInformation(
                    "StorageJanitor removed {WorkspaceFiles} unreferenced workspace file(s) and {TempFiles} orphaned temp WAV file(s), freeing {Megabytes:F2} MB.",
                    workspaceSwept.FilesRemoved,
                    tempSwept.FilesRemoved,
                    totalBytes / 1024.0 / 1024.0);
            }

            return new WorkspaceSweepResult(totalFiles, totalBytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return default;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "StorageJanitor sweep pass failed.");
            return default;
        }
    }
}

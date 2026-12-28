using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.Services;

public sealed class StorageCleanupWorker(
    AudioStorageOptions storage,
    IUserWorkspaceManager manager,
    AudioLimitsOptions limits,
    TimeProvider clock,
    ILogger<StorageCleanupWorker> logger) : BackgroundService
{
    private FileStream? _instanceLock;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(storage.RootPath);
        var lockPath = Path.Combine(storage.RootPath, ".instance.lock");
        try
        {
            _instanceLock = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                "Storage:AudioPath is already used by another SoundChanger instance. Only one instance per storage root is supported.",
                ex);
        }

        try
        {
            await manager.WipeStorageAsync(cancellationToken).ConfigureAwait(false);
            await base.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleaseInstanceLock();
            throw;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseInstanceLock();
        }
    }

    public override void Dispose()
    {
        ReleaseInstanceLock();
        base.Dispose();
    }

    private void ReleaseInstanceLock() =>
        Interlocked.Exchange(ref _instanceLock, null)?.Dispose();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(limits.StorageCleanupInterval, clock);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await RunCleanupAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    public async Task RunCleanupAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await manager.RunMaintenanceAsync(cancellationToken).ConfigureAwait(false);
            if (result.InactiveWorkspaces > 0 || result.OrphanedDirectories > 0 || result.UnusedFiles.FilesRemoved > 0)
            {
                logger.LogInformation(
                    "Removed {InactiveWorkspaces} workspaces, {OrphanedDirectories} orphaned folders and {UnusedFiles} unused files ({Megabytes:F2} MB).",
                    result.InactiveWorkspaces, result.OrphanedDirectories, result.UnusedFiles.FilesRemoved,
                    Format.Megabytes(result.UnusedFiles.BytesFreed));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning("Storage cleanup failed ({FailureType}).", ex.GetType().Name);
        }
    }
}

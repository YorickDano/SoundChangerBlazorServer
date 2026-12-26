using Microsoft.Extensions.Options;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Cleans leftover workspace directories on server startup and periodically
/// removes inactive workspaces, orphaned workspace directories, and stale
/// unused files inside active workspaces.
/// </summary>
public sealed class StorageCleanupWorker : BackgroundService
{
    private readonly AudioStorageOptions _storageOptions;
    private readonly IUserWorkspaceManager _workspaceManager;
    private readonly WorkspaceOptions _workspaceOptions;
    private readonly AudioLimitsOptions _limits;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<StorageCleanupWorker> _logger;
    private FileStream? _instanceLock;

    public StorageCleanupWorker(
        AudioStorageOptions storageOptions,
        IUserWorkspaceManager workspaceManager,
        IOptions<WorkspaceOptions> workspaceOptions,
        AudioLimitsOptions limits,
        TimeProvider timeProvider,
        ILogger<StorageCleanupWorker> logger)
    {
        _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(storageOptions));
        _workspaceManager = workspaceManager ?? throw new ArgumentNullException(nameof(workspaceManager));
        _workspaceOptions = workspaceOptions?.Value ?? throw new ArgumentNullException(nameof(workspaceOptions));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_storageOptions.RootPath);
        var lockPath = Path.Combine(_storageOptions.RootPath, ".instance.lock");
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
            await CleanOnStartupAsync(cancellationToken).ConfigureAwait(false);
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

    public Task CleanOnStartupAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            Directory.CreateDirectory(_storageOptions.RootPath);

            var directoryInfo = new DirectoryInfo(_storageOptions.RootPath);

            foreach (var subdirectory in directoryInfo.EnumerateDirectories())
            {
                cancellationToken.ThrowIfCancellationRequested();

                var isWorkspace = WorkspaceKey.IsValid(subdirectory.Name);
                if (!isWorkspace && !UserWorkspaceManager.IsTombstoneDirectoryName(subdirectory.Name))
                {
                    continue;
                }

                try
                {
                    subdirectory.Delete(recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Media paths can be resolved before a workspace is registered in memory.
                    if (isWorkspace)
                    {
                        throw new InvalidOperationException(
                            "Could not clear a previous audio workspace. Check Storage:AudioPath permissions and file locks.",
                            ex);
                    }

                    _logger.LogWarning("Could not remove detached audio directory ({DirectorySummary}, {FailureType}).",
                        LogRedaction.Summarize(subdirectory.Name), ex.GetType().Name);
                }
            }
        }, cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_limits.StorageCleanupInterval, _timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await RunCleanupAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    public async Task RunCleanupAsync(CancellationToken cancellationToken = default)
    {
        var inactiveWorkspaces = 0;
        var orphanedDirectories = 0;
        FileCleanupResult unusedFiles = default;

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
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Inactive workspace cleanup pass failed ({FailureType}).", ex.GetType().Name);
        }

        try
        {
            unusedFiles = await _workspaceManager.DeleteUnusedFilesAsync(
                _limits.UnreferencedFileTtl,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Unused audio file cleanup pass failed ({FailureType}).", ex.GetType().Name);
        }

        if (inactiveWorkspaces > 0 || orphanedDirectories > 0 || unusedFiles.FilesRemoved > 0)
        {
            _logger.LogInformation(
                "StorageCleanupWorker removed {InactiveWorkspaces} inactive workspace(s), {OrphanedDirectories} orphaned directory(ies), and {UnusedFiles} unused file(s), freeing {Megabytes:F2} MB.",
                inactiveWorkspaces,
                orphanedDirectories,
                unusedFiles.FilesRemoved,
                Format.Megabytes(unusedFiles.BytesFreed));
        }
    }
}

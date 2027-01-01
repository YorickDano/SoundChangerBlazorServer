using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

internal readonly record struct RemovedWorkspace(UserWorkspace Workspace, string? Folder);

public sealed class WorkspaceManager : IUserWorkspaceManager
{
    // CapacityLock -> RegistryLock. Never reserve bytes, invoke subscribers, scan or
    // recursively delete folders under RegistryLock. Only the rename must be atomic with removal.
    internal Lock RegistryLock { get; } = new();
    internal string RootPath { get; }
    internal WorkspaceFolders Folders { get; }
    internal WorkspaceLimits Storage { get; }
    internal GuestTransfer Transfer { get; }
    private readonly WorkspaceCleanup _cleanup;
    private readonly IYoutubeDownloader _youtubeDownloader;
    private readonly TimeProvider _timeProvider;
    private readonly AudioLimitsOptions _limits;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeSpan _guestRevocationTtl;
    private readonly AudioJobScheduler _jobScheduler;
    private readonly ConcurrentDictionary<string, UserWorkspace> _workspaces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revokedGuestKeys = new(StringComparer.Ordinal);

    public WorkspaceManager(
        AudioStorageOptions storageOptions,
        IYoutubeDownloader youtubeDownloader,
        AudioJobScheduler jobScheduler,
        TimeProvider timeProvider,
        AudioLimitsOptions limits,
        ILoggerFactory loggerFactory,
        WorkspaceOptions? workspaceOptions = null)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(storageOptions.RootPath);
        ArgumentNullException.ThrowIfNull(youtubeDownloader);
        ArgumentNullException.ThrowIfNull(jobScheduler);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        RootPath = Path.GetFullPath(storageOptions.RootPath);
        _youtubeDownloader = youtubeDownloader;
        _jobScheduler = jobScheduler;
        _timeProvider = timeProvider;
        _limits = limits;
        _loggerFactory = loggerFactory;
        var settings = workspaceOptions ?? new WorkspaceOptions();
        _guestRevocationTtl = TimeSpan.FromTicks(Math.Max(settings.CookieLifetime.Ticks, limits.GuestMaxLifetime.Ticks));
        Folders = new WorkspaceFolders(loggerFactory.CreateLogger<WorkspaceFolders>());
        _cleanup = new WorkspaceCleanup(this, settings, limits, timeProvider, loggerFactory.CreateLogger<WorkspaceCleanup>());
        Storage = new WorkspaceLimits(this, _cleanup, limits);
        Transfer = new GuestTransfer(this, Storage, limits, timeProvider, loggerFactory.CreateLogger<GuestTransfer>());
    }

    internal ICollection<UserWorkspace> All => _workspaces.Values;
    internal UserWorkspace? Find(string key) => _workspaces.GetValueOrDefault(key);

    public IUserWorkspace GetOrCreate(string workspaceKey, string? clientIp = null)
    {
        WorkspaceKey.ThrowIfInvalid(workspaceKey);
        if (Find(workspaceKey) is { } current)
        {
            current.MarkActive();
            if (!current.IsClosed)
            {
                return current;
            }
        }

        var removed = new List<RemovedWorkspace>();
        try
        {
            lock (RegistryLock)
            {
                if (Find(workspaceKey) is { } existing)
                {
                    existing.MarkActive();
                    return existing;
                }

                string? ownerIp = null;
                if (WorkspaceKey.IsGuest(workspaceKey))
                {
                    if (IsGuestKeyRevoked(workspaceKey))
                    {
                        throw UserFacingException.WorkspaceExpired();
                    }

                    ownerIp = ClientKey.For(clientIp);
                    Storage.CheckGuestLimits(workspaceKey, ownerIp, removed);
                }

                var created = new UserWorkspace(workspaceKey, Path.Combine(RootPath, workspaceKey),
                    _youtubeDownloader, _jobScheduler, _timeProvider, _limits, _loggerFactory, Storage, ownerIp);
                _workspaces[workspaceKey] = created;
                return created;
            }
        }
        finally
        {
            FinishRemoval(removed);
        }
    }

    public bool TryGet(string workspaceKey, out IUserWorkspace? workspace)
    {
        workspace = WorkspaceKey.IsValid(workspaceKey) ? Find(workspaceKey) : null;
        return workspace is not null;
    }

    public bool IsGuestKeyRevoked(string workspaceKey) =>
        WorkspaceKey.IsGuest(workspaceKey) && _revokedGuestKeys.TryGetValue(workspaceKey, out var expires)
            && expires > _timeProvider.GetUtcNow();

    internal void ForgetExpiredKeys(DateTimeOffset now)
    {
        foreach (var pair in _revokedGuestKeys)
        {
            if (pair.Value <= now)
            {
                _revokedGuestKeys.TryRemove(pair);
            }
        }
    }

    public string? ResolveFilePath(string workspaceKey, string fileName)
    {
        if (!WorkspaceKey.IsValid(workspaceKey)
            || string.IsNullOrWhiteSpace(fileName)
            || fileName != Path.GetFileName(fileName)
            || fileName.Contains('/')
            || fileName.Contains('\\')
            || fileName.Contains('\0'))
        {
            return null;
        }

        var workspaceRoot = Path.Combine(RootPath, workspaceKey);
        var fullPath = Path.GetFullPath(Path.Combine(workspaceRoot, fileName));
        if (!WorkspacePathGuard.IsWithinRoot(workspaceRoot, fullPath) || !File.Exists(fullPath))
        {
            return null;
        }

        return fullPath;
    }

    public Task<GuestAdoptionResult> MoveGuestWorkspaceToUserAsync(
        string guestWorkspaceKey, string userWorkspaceKey, CancellationToken cancellationToken = default) =>
        Transfer.MoveAsync(guestWorkspaceKey, userWorkspaceKey, cancellationToken);

    internal int CompleteTransfer(string guestKey, bool forcedMove)
    {
        UserWorkspace? guest;
        lock (RegistryLock)
        {
            _revokedGuestKeys[guestKey] = _timeProvider.GetUtcNow().Add(_guestRevocationTtl);
            if (!_workspaces.TryRemove(guestKey, out guest) || !guest.TryMarkClosed(WorkspaceCloseReason.Moved))
            {
                return 0;
            }
        }

        // Cancellation can synchronously invoke callbacks that acquire other workspace locks.
        return guest.NotifyClosed(forcedMove);
    }

    internal bool TryRemove(UserWorkspace workspace, WorkspaceCloseReason reason, List<RemovedWorkspace> removed)
    {
        lock (RegistryLock)
        {
            if (Find(workspace.WorkspaceKey) != workspace || !workspace.TryCloseIfIdle(reason, _cleanup))
            {
                return false;
            }

            _workspaces.TryRemove(workspace.WorkspaceKey, out _);
            removed.Add(new(workspace, Folders.TryRenameForDeletion(workspace.RootPath)));
            return true;
        }
    }

    // Call subscribers and delete only after all manager locks are released.
    internal void FinishRemoval(List<RemovedWorkspace> removed)
    {
        foreach (var (workspace, folder) in removed)
        {
            workspace.NotifyClosed();
            if (folder is not null)
            {
                Folders.TryDelete(folder);
            }
        }
    }

    public Task<MaintenanceResult> RunMaintenanceAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => _cleanup.Run(cancellationToken), cancellationToken);

    public Task WipeStorageAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => _cleanup.Wipe(cancellationToken), cancellationToken);
}

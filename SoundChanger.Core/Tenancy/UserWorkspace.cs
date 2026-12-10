using SoundChanger.Core.Services;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Core.Tenancy;

public sealed class UserWorkspace : IUserWorkspace
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly TimeProvider _timeProvider;
    private readonly Lock _reservationLock = new();
    private readonly HashSet<string> _reservedPaths = new(PathComparer);
    private readonly AudioService _audioService;
    private long _lastAccessedUtcTicks;
    private int _activeCircuits;

    public UserWorkspace(
        string workspaceKey,
        string rootPath,
        IYoutubeDownloader youtubeDownloader,
        TimeProvider? timeProvider = null)
    {
        if (!Tenancy.WorkspaceKey.IsValid(workspaceKey))
        {
            throw new ArgumentException($"Invalid workspace key '{workspaceKey}'.", nameof(workspaceKey));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ArgumentNullException.ThrowIfNull(youtubeDownloader);

        WorkspaceKey = workspaceKey;
        RootPath = Path.GetFullPath(rootPath);
        IsGuest = Tenancy.WorkspaceKey.IsGuest(workspaceKey);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lastAccessedUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        _audioService = new AudioService(RootPath, youtubeDownloader, this);
    }

    public string WorkspaceKey { get; }

    public string RootPath { get; }

    public IAudioService AudioService => _audioService;

    public bool IsGuest { get; }

    public DateTimeOffset LastAccessedUtc =>
        new(Interlocked.Read(ref _lastAccessedUtcTicks), TimeSpan.Zero);

    public int ActiveCircuits => Volatile.Read(ref _activeCircuits);

    public void Touch() =>
        Interlocked.Exchange(ref _lastAccessedUtcTicks, _timeProvider.GetUtcNow().UtcTicks);

    public void EnterCircuit()
    {
        Interlocked.Increment(ref _activeCircuits);
        Touch();
    }

    public void ExitCircuit()
    {
        while (true)
        {
            var current = Volatile.Read(ref _activeCircuits);
            if (current <= 0)
            {
                break;
            }

            if (Interlocked.CompareExchange(ref _activeCircuits, current - 1, current) == current)
            {
                break;
            }
        }

        Touch();
    }

    public string ReserveUniqueFileName(
        string baseName,
        Func<string, bool>? isPathInUse,
        params string[] extensions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseName);
        if (extensions.Length == 0)
        {
            throw new ArgumentException("At least one extension is required.", nameof(extensions));
        }

        lock (_reservationLock)
        {
            var candidate = baseName;
            var suffix = 1;

            while (extensions.Any(extension =>
                   {
                       var path = Path.Combine(RootPath, candidate + extension);
                       return File.Exists(path)
                              || _reservedPaths.Contains(path)
                              || (isPathInUse?.Invoke(path) ?? false);
                   }))
            {
                candidate = $"{baseName}_{++suffix}";
            }

            foreach (var extension in extensions)
            {
                _reservedPaths.Add(Path.Combine(RootPath, candidate + extension));
            }

            return candidate;
        }
    }

    public void ReleaseReservedPaths(params string[] paths)
    {
        lock (_reservationLock)
        {
            foreach (var path in paths)
            {
                if (!string.IsNullOrEmpty(path))
                {
                    _reservedPaths.Remove(path);
                }
            }
        }
    }

    public void Dispose() => _audioService.Dispose();
}

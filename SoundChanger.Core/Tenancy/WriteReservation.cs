namespace SoundChanger.Core.Tenancy;

/// <summary>
/// Unified, disposable reservation holding both an optional disk-byte budget and
/// one or more protected file or directory paths within a workspace.
/// Call <see cref="ReleaseBytes"/> once bytes are written to disk before checking
/// actual quota usage, and dispose once files are registered or cleaned up.
/// </summary>
public sealed class WriteReservation : IDisposable
{
    private Action? _releaseBytes;
    private Action? _releasePaths;

    internal WriteReservation(
        long reservedBytes,
        IReadOnlyList<string> reservedPaths,
        long remainingBytesBeforeReservation,
        Action? releaseBytes,
        Action? releasePaths)
    {
        ReservedBytes = reservedBytes;
        ReservedPaths = reservedPaths;
        RemainingBytes = remainingBytesBeforeReservation;
        _releaseBytes = releaseBytes;
        _releasePaths = releasePaths;
    }

    public long ReservedBytes { get; }

    public IReadOnlyList<string> ReservedPaths { get; }

    /// <summary>Bytes available in the workspace before this reservation was applied.</summary>
    public long RemainingBytes { get; }

    /// <summary>
    /// Releases the upfront byte estimate while keeping path reservations active
    /// until <see cref="Dispose"/> is called. Safe to call multiple times.
    /// </summary>
    public void ReleaseBytes() =>
        Interlocked.Exchange(ref _releaseBytes, null)?.Invoke();

    public void Dispose()
    {
        ReleaseBytes();
        Interlocked.Exchange(ref _releasePaths, null)?.Invoke();
    }
}

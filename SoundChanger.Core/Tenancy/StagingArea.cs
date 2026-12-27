using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

/// <summary>
/// Isolated per-operation staging directory under <c>.dl/&lt;guid&gt;</c> backed by a
/// <see cref="WriteReservation"/>. Disposing deletes the staging directory and releases
/// any remaining byte and path reservations idempotently.
/// </summary>
public sealed class StagingArea : IDisposable
{
    private readonly WriteReservation _reservation;
    private readonly Action _onDeleted;
    private int _disposed;

    internal StagingArea(string directoryPath, WriteReservation reservation, Action onDeleted)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentNullException.ThrowIfNull(reservation);
        ArgumentNullException.ThrowIfNull(onDeleted);

        DirectoryPath = Path.GetFullPath(directoryPath);
        _reservation = reservation;
        _onDeleted = onDeleted;
    }

    public string DirectoryPath { get; }

    /// <summary>Bytes available in the workspace before this staging reservation was applied.</summary>
    public long RemainingBytes => _reservation.RemainingBytes;

    /// <summary>
    /// Resolves <paramref name="fileName"/> inside <see cref="DirectoryPath"/>, rejecting
    /// traversal outside the staging directory.
    /// </summary>
    public string GetPath(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var fullPath = Path.GetFullPath(Path.Combine(DirectoryPath, fileName));
        if (!WorkspacePathGuard.IsWithinRoot(DirectoryPath, fullPath))
        {
            throw new ArgumentException("Staging file path escapes the staging directory.", nameof(fileName));
        }

        return fullPath;
    }

    internal void ReleaseBytes() => _reservation.ReleaseBytes();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (StorageFileHelper.TryDeleteDirectory(DirectoryPath))
            {
                _onDeleted();
            }
        }
        finally
        {
            _reservation.Dispose();
        }
    }
}

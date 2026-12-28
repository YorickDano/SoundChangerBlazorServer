using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Tenancy;

/// <summary>
/// Isolated per-operation staging directory under <c>.dl/&lt;guid&gt;</c> backed by a
/// <see cref="WriteReservation"/>. Disposing deletes the staging directory and releases
/// any remaining byte and path reservations idempotently.
/// </summary>
public sealed class StagingArea : IDisposable
{
    private int _disposed;

    internal StagingArea(string directoryPath, WriteReservation reservation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentNullException.ThrowIfNull(reservation);

        DirectoryPath = Path.GetFullPath(directoryPath);
        Reservation = reservation;
    }

    public string DirectoryPath { get; }

    internal WriteReservation Reservation { get; }

    internal void ReserveAdditionalBytes(long bytes) =>
        Reservation.Adjust(checked(Reservation.Bytes + bytes));

    internal void AdjustToActualSize() =>
        Reservation.MarkWritten(StorageFileHelper.GetDirectorySizeBytes(DirectoryPath, requireComplete: true));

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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            StorageFileHelper.TryDeleteDirectory(DirectoryPath);
        }
        finally
        {
            Reservation.Dispose();
        }
    }
}

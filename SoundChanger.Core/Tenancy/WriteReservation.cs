namespace SoundChanger.Core.Tenancy;

/// <summary>Holds capacity and protects paths until registration or rollback.</summary>
public sealed class WriteReservation : IDisposable
{
    private readonly Action<long, long> _changeBytes;
    private Action? _releasePaths;
    private long _bytes;
    private long _pendingBytes;
    private int _disposed;

    internal WriteReservation(long bytes, Action<long, long> changeBytes, Action? releasePaths)
    {
        _bytes = bytes;
        _pendingBytes = bytes;
        _changeBytes = changeBytes;
        _releasePaths = releasePaths;
    }

    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>Single owner. Failed growth leaves the existing reservation intact.</summary>
    internal void Adjust(long newBytes) => Resize(newBytes, written: false);

    // The volume's free-space reading already includes the finished file. Keep its quota
    // charge until registration, but reserve disk space only for future writes.
    internal void MarkWritten(long actualBytes) => Resize(actualBytes, written: true);

    private void Resize(long newBytes, bool written)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var delta = Math.Max(0, newBytes) - Bytes;
        var pending = written ? 0 : Math.Max(0, _pendingBytes + delta);
        if (delta != 0 || pending != _pendingBytes)
        {
            _changeBytes(delta, pending - _pendingBytes);
            _pendingBytes = pending;
            Interlocked.Add(ref _bytes, delta);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var held = Interlocked.Exchange(ref _bytes, 0);
        if (held > 0)
        {
            _changeBytes(-held, -_pendingBytes);
        }

        Interlocked.Exchange(ref _releasePaths, null)?.Invoke();
    }
}

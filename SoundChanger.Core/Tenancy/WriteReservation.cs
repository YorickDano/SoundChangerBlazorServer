namespace SoundChanger.Core.Tenancy;

/// <summary>Holds capacity and protects paths until registration or rollback.</summary>
public sealed class WriteReservation : IDisposable
{
    private readonly Action<long> _changeBytes;
    private Action? _releasePaths;
    private long _bytes;
    private int _disposed;

    internal WriteReservation(long bytes, Action<long> changeBytes, Action? releasePaths)
    {
        _bytes = bytes;
        _changeBytes = changeBytes;
        _releasePaths = releasePaths;
    }

    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>Single owner. Failed growth leaves the existing reservation intact.</summary>
    internal void Adjust(long newBytes)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var delta = Math.Max(0, newBytes) - Bytes;
        if (delta != 0)
        {
            _changeBytes(delta);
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
            _changeBytes(-held);
        }

        Interlocked.Exchange(ref _releasePaths, null)?.Invoke();
    }
}

namespace SoundChanger.Core.Tenancy;

public sealed class SpaceReservation : IDisposable
{
    private Action? _release;

    internal SpaceReservation(long remainingBytesBeforeReservation, Action release)
    {
        RemainingBytes = remainingBytesBeforeReservation;
        _release = release;
    }

    /// <summary>Bytes available before this reservation was applied.</summary>
    public long RemainingBytes { get; }

    public void Dispose()
    {
        Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FirstReadHookStream(
    byte[] data,
    Func<CancellationToken, Task> onFirstRead) : MemoryStream(data, writable: false)
{
    private bool _invoked;

    public FirstReadHookStream(byte[] data, Action onFirstRead)
        : this(data, _ => { onFirstRead(); return Task.CompletedTask; })
    {
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_invoked)
        {
            _invoked = true;
            await onFirstRead(cancellationToken).ConfigureAwait(false);
        }

        return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }
}

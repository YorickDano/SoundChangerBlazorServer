namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// Manages a page-scoped <see cref="CancellationTokenSource"/> for interactive
/// Blazor ViewModels so closing or navigating away cancels in-flight async work
/// without throwing <see cref="ObjectDisposedException"/>.
/// </summary>
internal sealed class ViewModelCancellation : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private volatile bool _disposed;

    public bool IsDisposed => _disposed;

    public bool IsCancellationRequested => _disposed || _cts.IsCancellationRequested;

    public CancellationToken Token => _disposed ? new CancellationToken(canceled: true) : _cts.Token;

    public CancellationTokenSource CreateLinked(CancellationToken externalToken) =>
        _disposed
            ? new CancellationTokenSource(TimeSpan.Zero)
            : CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, externalToken);

    /// <summary>
    /// Runs <paramref name="action"/> with a token linked to both this ViewModel's lifetime
    /// and <paramref name="externalToken"/>, returning <paramref name="onLifetimeCanceled"/>
    /// if the ViewModel was disposed while <paramref name="externalToken"/> was not canceled.
    /// </summary>
    public async Task<T?> RunLinkedAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken externalToken,
        T? onLifetimeCanceled = default)
    {
        using var linkedCts = CreateLinked(externalToken);
        try
        {
            return await action(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsCancellationRequested && !externalToken.IsCancellationRequested)
        {
            return onLifetimeCanceled;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _cts.Dispose();
    }
}

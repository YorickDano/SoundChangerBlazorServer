namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// Manages a page-scoped <see cref="CancellationTokenSource"/> for interactive
/// Blazor ViewModels so closing or navigating away cancels in-flight async work
/// without throwing <see cref="ObjectDisposedException"/>.
/// </summary>
internal sealed class ViewModelCancellation : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _token;
    private int _disposed;

    public ViewModelCancellation()
    {
        _token = _cts.Token;
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public bool IsCancellationRequested => IsDisposed || _token.IsCancellationRequested;

    public CancellationToken Token => IsDisposed ? new CancellationToken(canceled: true) : _token;

    public CancellationTokenSource CreateLinked(CancellationToken externalToken)
    {
        if (IsDisposed)
        {
            return CreateCanceledTokenSource();
        }

        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(_token, externalToken);
        }
        catch (ObjectDisposedException)
        {
            return CreateCanceledTokenSource();
        }
    }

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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _cts.Dispose();
    }

    private static CancellationTokenSource CreateCanceledTokenSource()
    {
        var cts = new CancellationTokenSource();
        cts.Cancel();
        return cts;
    }
}

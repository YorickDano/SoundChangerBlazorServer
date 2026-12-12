namespace SoundChanger.Tests.Testing.Fixtures;

/// <summary>
/// Tracks owned <see cref="IDisposable"/> instances and disposes them in reverse (LIFO) order.
/// </summary>
internal sealed class DisposableBag : IDisposable
{
    private readonly List<IDisposable> _items = [];

    public T Track<T>(T disposable) where T : IDisposable
    {
        ArgumentNullException.ThrowIfNull(disposable);
        _items.Add(disposable);
        return disposable;
    }

    public void Dispose()
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            _items[i].Dispose();
        }

        _items.Clear();
    }
}

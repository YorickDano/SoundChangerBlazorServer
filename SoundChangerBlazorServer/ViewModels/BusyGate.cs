namespace SoundChangerBlazorServer.ViewModels;

/// <summary>
/// Busy flag with generations: a superseded operation can neither clear the new one's
/// busy state nor overwrite its errors. ViewModels run on the circuit dispatcher,
/// so no locking is required.
/// </summary>
public sealed class BusyGate
{
    private long _last;
    private long _active; // _active == 0 -> idle

    public bool IsBusy => _active != 0;

    public string? Operation { get; private set; }

    public bool TryEnter(string operation, out long generation)
    {
        if (IsBusy)
        {
            generation = 0;
            return false;
        }

        generation = _active = ++_last;
        Operation = operation;
        return true;
    }

    public bool IsCurrent(long generation) => generation != 0 && _active == generation;

    public void Exit(long generation)
    {
        if (IsCurrent(generation))
        {
            Supersede();
        }
    }

    /// <summary>
    /// Marks the currently running operation stale so the next <see cref="TryEnter"/> succeeds immediately.
    /// </summary>
    public void Supersede()
    {
        _active = 0;
        Operation = null;
    }
}

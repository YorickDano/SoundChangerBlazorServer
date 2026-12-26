namespace SoundChanger.Core.Utils;

/// <summary>
/// Invokes multicast event subscribers individually so one throwing listener
/// never breaks subsequent listeners or fails the publishing operation.
/// </summary>
internal static class SafeEvents
{
    public static void Raise(Action? handlers, string eventName, Action<string, Exception?>? onError = null)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (var entry in handlers.GetInvocationList())
        {
            try
            {
                ((Action)entry)();
            }
            catch (Exception ex)
            {
                (onError ?? CoreDiagnostics.Warn)($"{eventName} subscriber threw: {ex.GetType().Name}", null);
            }
        }
    }

    public static void Raise<T>(Action<T>? handlers, T arg, string eventName, Action<string, Exception?>? onError = null)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (var entry in handlers.GetInvocationList())
        {
            try
            {
                ((Action<T>)entry)(arg);
            }
            catch (Exception ex)
            {
                (onError ?? CoreDiagnostics.Warn)($"{eventName} subscriber threw: {ex.GetType().Name}", null);
            }
        }
    }
}

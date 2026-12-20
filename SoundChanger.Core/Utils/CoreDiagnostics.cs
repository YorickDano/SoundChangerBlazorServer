namespace SoundChanger.Core.Utils;

/// <summary>
/// Minimal diagnostic hook allowing host applications to route Core warnings
/// to structured logging without introducing framework dependencies in Core.
/// </summary>
public static class CoreDiagnostics
{
    private static Action<string, Exception?>? _sink;

    public static void Configure(Action<string, Exception?>? sink) =>
        Volatile.Write(ref _sink, sink);

    internal static void Warn(string message, Exception? exception = null)
    {
        var sink = Volatile.Read(ref _sink);
        if (sink is null)
        {
            return;
        }

        try
        {
            sink(message, exception);
        }
        catch
        {
            // Never let a diagnostics sink break audio or workspace operations.
        }
    }
}

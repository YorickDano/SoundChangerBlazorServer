using System.Diagnostics;

namespace SoundChangerBlazorServer.Utils;

/// <summary>
/// Formats generic UI error messages with a short correlation ID that matches
/// the server log entry, avoiding leaking raw exception text to users.
/// </summary>
public static class UiErrorFormatting
{
    public static string WithCorrelationId(string genericMessage, out string correlationId)
    {
        if (Activity.Current is { TraceId: var traceId } && traceId != default)
        {
            correlationId = traceId.ToString()[..8];
        }
        else
        {
            correlationId = Guid.NewGuid().ToString("N")[..8];
        }

        return $"{genericMessage} (ref: {correlationId})";
    }
}

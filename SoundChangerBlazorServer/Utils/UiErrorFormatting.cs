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
        var traceId = Activity.Current?.TraceId.ToString();
        correlationId = !string.IsNullOrEmpty(traceId) && traceId.Length >= 8
            ? traceId[..8]
            : Guid.NewGuid().ToString("N")[..8];

        return $"{genericMessage} (ref: {correlationId})";
    }
}

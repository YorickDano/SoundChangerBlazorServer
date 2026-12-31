namespace SoundChangerBlazorServer.Utils;

internal static class Aria
{
    // Razor minimizes true boolean attributes and omits false ones. ARIA needs both values.
    public static string Bool(bool value) => value ? "true" : "false";
}

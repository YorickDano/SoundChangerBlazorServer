namespace SoundChanger.Core.Tenancy;

/// <summary>
/// Canonicalizes optional client IP strings so missing or blank addresses collapse
/// into a single shared bucket across workspace limits, circuit caps, and rate limiting.
/// </summary>
public static class ClientKey
{
    public const string Unknown = "unknown";

    public static string For(string? ip) =>
        string.IsNullOrWhiteSpace(ip) ? Unknown : ip.Trim();
}

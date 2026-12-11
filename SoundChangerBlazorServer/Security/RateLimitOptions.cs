namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Per-caller limits for expensive interactive actions (bound from the
/// <c>RateLimits</c> section). Signed-in users are limited per account,
/// guests per client IP (IPv6 per /64), since guest workspaces are free to recreate.
/// </summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimits";

    public bool Enabled { get; set; } = true;

    /// <summary>YouTube searches and playlist lookups (YouTube Data API quota).</summary>
    public RateLimitRule Search { get; set; } = new() { PermitLimit = 30, WindowSeconds = 600 };

    /// <summary>YouTube audio downloads.</summary>
    public RateLimitRule Download { get; set; } = new() { PermitLimit = 15, WindowSeconds = 600 };

    /// <summary>File uploads.</summary>
    public RateLimitRule Upload { get; set; } = new() { PermitLimit = 10, WindowSeconds = 600 };

    /// <summary>Effect exports and cuts.</summary>
    public RateLimitRule Process { get; set; } = new() { PermitLimit = 40, WindowSeconds = 600 };
}

public sealed class RateLimitRule
{
    public int PermitLimit { get; set; }

    public int WindowSeconds { get; set; }
}

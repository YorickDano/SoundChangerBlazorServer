using Microsoft.Extensions.Options;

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

    /// <summary>YouTube searches and playlist lookups for signed-in users (YouTube Data API quota).</summary>
    public RateLimitRule Search { get; set; } = new() { PermitLimit = 30, WindowSeconds = 600 };

    /// <summary>Stricter YouTube search and playlist lookup limit for anonymous guests.</summary>
    public RateLimitRule GuestSearch { get; set; } = new() { PermitLimit = 10, WindowSeconds = 600 };

    /// <summary>YouTube audio downloads.</summary>
    public RateLimitRule Download { get; set; } = new() { PermitLimit = 15, WindowSeconds = 600 };

    /// <summary>File uploads.</summary>
    public RateLimitRule Upload { get; set; } = new() { PermitLimit = 10, WindowSeconds = 600 };

    /// <summary>Effect exports and cuts.</summary>
    public RateLimitRule Process { get; set; } = new() { PermitLimit = 40, WindowSeconds = 600 };

    /// <summary>Process-wide cap for YouTube searches across all callers.</summary>
    public RateLimitRule GlobalSearch { get; set; } = new() { PermitLimit = 200, WindowSeconds = 600 };

    /// <summary>Process-wide cap for YouTube downloads across all callers.</summary>
    public RateLimitRule GlobalDownload { get; set; } = new() { PermitLimit = 60, WindowSeconds = 600 };

    /// <summary>Process-wide cap for file uploads across all callers.</summary>
    public RateLimitRule GlobalUpload { get; set; } = new() { PermitLimit = 60, WindowSeconds = 600 };

    /// <summary>Process-wide cap for audio processing/cut exports across all callers.</summary>
    public RateLimitRule GlobalProcess { get; set; } = new() { PermitLimit = 150, WindowSeconds = 600 };

    public bool IsValid(out string? error)
    {
        if (!Enabled)
        {
            error = null;
            return true;
        }

        if (!ValidateRule(Search, nameof(Search), out error)
            || !ValidateRule(GuestSearch, nameof(GuestSearch), out error)
            || !ValidateRule(Download, nameof(Download), out error)
            || !ValidateRule(Upload, nameof(Upload), out error)
            || !ValidateRule(Process, nameof(Process), out error)
            || !ValidateRule(GlobalSearch, nameof(GlobalSearch), out error)
            || !ValidateRule(GlobalDownload, nameof(GlobalDownload), out error)
            || !ValidateRule(GlobalUpload, nameof(GlobalUpload), out error)
            || !ValidateRule(GlobalProcess, nameof(GlobalProcess), out error))
        {
            return false;
        }

        error = null;
        return true;
    }

    private static bool ValidateRule(RateLimitRule? rule, string name, out string? error)
    {
        if (rule is null)
        {
            error = $"{SectionName}:{name} must be configured when {SectionName}:Enabled is true.";
            return false;
        }

        if (rule.PermitLimit < 1)
        {
            error = $"{SectionName}:{name}:{nameof(RateLimitRule.PermitLimit)} must be at least 1.";
            return false;
        }

        if (rule.WindowSeconds < 1)
        {
            error = $"{SectionName}:{name}:{nameof(RateLimitRule.WindowSeconds)} must be at least 1.";
            return false;
        }

        error = null;
        return true;
    }
}

public sealed class RateLimitRule
{
    public int PermitLimit { get; set; }

    public int WindowSeconds { get; set; }
}

public sealed class RateLimitOptionsValidator : IValidateOptions<RateLimitOptions>
{
    public ValidateOptionsResult Validate(string? name, RateLimitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.IsValid(out var error)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(error ?? "RateLimits configuration is invalid.");
    }
}

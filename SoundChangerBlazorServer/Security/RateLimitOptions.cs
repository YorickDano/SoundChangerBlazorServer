using System.ComponentModel.DataAnnotations;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Per-caller limits for expensive interactive actions (bound from the
/// <c>RateLimits</c> section). Signed-in users are limited per account,
/// guests per client IP (IPv6 per /56), since guest workspaces are free to recreate.
/// </summary>
public sealed class RateLimitOptions : IValidatableObject
{
    public const string SectionName = "RateLimits";

    public bool Enabled { get; set; } = true;

    /// <summary>Maximum percentage of each global action budget available to guests.</summary>
    [Range(1, 100)]
    public int GuestGlobalSharePercent { get; set; } = 50;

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

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        var rules = new (RateLimitRule? Rule, string Name)[]
        {
            (Search, nameof(Search)),
            (GuestSearch, nameof(GuestSearch)),
            (Download, nameof(Download)),
            (Upload, nameof(Upload)),
            (Process, nameof(Process)),
            (GlobalSearch, nameof(GlobalSearch)),
            (GlobalDownload, nameof(GlobalDownload)),
            (GlobalUpload, nameof(GlobalUpload)),
            (GlobalProcess, nameof(GlobalProcess))
        };

        foreach (var (rule, name) in rules)
        {
            if (rule is null)
            {
                yield return new ValidationResult(
                    $"{SectionName}:{name} must be configured when {SectionName}:Enabled is true.",
                    [name]);
                continue;
            }

            var ruleResults = new List<ValidationResult>();
            if (!Validator.TryValidateObject(rule, new ValidationContext(rule), ruleResults, validateAllProperties: true))
            {
                foreach (var result in ruleResults)
                {
                    yield return new ValidationResult(
                        $"{SectionName}:{name}: {result.ErrorMessage}",
                        [name]);
                }
            }
        }
    }
}

public sealed class RateLimitRule
{
    [Range(1, int.MaxValue)]
    public int PermitLimit { get; set; }

    [Range(1, int.MaxValue)]
    public int WindowSeconds { get; set; }
}

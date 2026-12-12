namespace SoundChangerBlazorServer.Security;

public sealed class SecurityHeadersOptions
{
    public const string SectionName = "SecurityHeaders";

    /// <summary>When true, attaches baseline browser security headers to HTTP responses.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// When true, emits <c>Content-Security-Policy-Report-Only</c> instead of enforcing
    /// <c>Content-Security-Policy</c>. Useful when verifying new third-party asset hosts.
    /// </summary>
    public bool CspReportOnly { get; set; }
}

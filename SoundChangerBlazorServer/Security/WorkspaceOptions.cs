namespace SoundChangerBlazorServer.Security;

public sealed class WorkspaceOptions
{
    public const string SectionName = "Workspace";

    public int GuestIdleTimeoutMinutes { get; set; } = 120;

    public int UserIdleTimeoutMinutes { get; set; } = 720;

    public int CleanupIntervalMinutes { get; set; } = 15;

    public int CookieLifetimeDays { get; set; } = 7;

    public TimeSpan GuestIdleTimeout =>
        TimeSpan.FromMinutes(Math.Max(1, GuestIdleTimeoutMinutes));

    public TimeSpan UserIdleTimeout =>
        TimeSpan.FromMinutes(Math.Max(1, UserIdleTimeoutMinutes));

    public TimeSpan CleanupInterval =>
        TimeSpan.FromMinutes(Math.Max(1, CleanupIntervalMinutes));

    public TimeSpan CookieLifetime =>
        TimeSpan.FromDays(Math.Max(1, CookieLifetimeDays));
}

using System.ComponentModel.DataAnnotations;

namespace SoundChanger.Core.Options;

public sealed class WorkspaceOptions
{
    public const string SectionName = "Workspace";

    [Range(1, 43_200)]
    public int GuestIdleTimeoutMinutes { get; set; } = 120;

    [Range(1, 43_200)]
    public int UserIdleTimeoutMinutes { get; set; } = 720;

    [Range(1, 365)]
    public int CookieLifetimeDays { get; set; } = 7;

    [Range(1, 365)]
    public int MaxSessionLifetimeDays { get; set; } = 30;

    public TimeSpan GuestIdleTimeout =>
        TimeSpan.FromMinutes(Math.Max(1, GuestIdleTimeoutMinutes));

    public TimeSpan UserIdleTimeout =>
        TimeSpan.FromMinutes(Math.Max(1, UserIdleTimeoutMinutes));

    public TimeSpan CookieLifetime =>
        TimeSpan.FromDays(Math.Max(1, CookieLifetimeDays));

    public TimeSpan MaxSessionLifetime =>
        TimeSpan.FromDays(Math.Max(1, MaxSessionLifetimeDays));
}

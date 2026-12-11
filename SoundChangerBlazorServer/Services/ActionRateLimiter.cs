using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;

namespace SoundChangerBlazorServer.Services;

public enum RateLimitedAction
{
    Search,
    Download,
    Upload,
    Process
}

public sealed class RateLimitExceededException : UserFacingException
{
    public RateLimitExceededException(TimeSpan? retryAfter)
        : base(BuildMessage(retryAfter))
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }

    private static string BuildMessage(TimeSpan? retryAfter)
    {
        if (retryAfter is not { } wait || wait <= TimeSpan.Zero)
        {
            return "Too many requests. Please wait a little and try again.";
        }

        var seconds = (int)Math.Ceiling(wait.TotalSeconds);
        return seconds >= 120
            ? string.Create(CultureInfo.InvariantCulture, $"Too many requests. Please try again in {Math.Ceiling(seconds / 60.0):F0} minutes.")
            : string.Create(CultureInfo.InvariantCulture, $"Too many requests. Please try again in {seconds} seconds.");
    }
}

/// <summary>
/// Rate limits interactive Blazor actions. These run over the SignalR circuit,
/// so ASP.NET Core's HTTP rate-limiting middleware never sees them.
/// </summary>
public sealed class ActionRateLimiter : IDisposable
{
    private readonly bool _enabled;
    private readonly Dictionary<RateLimitedAction, PartitionedRateLimiter<string>> _limiters;

    public ActionRateLimiter(IOptions<RateLimitOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value;
        _enabled = value.Enabled;
        _limiters = new Dictionary<RateLimitedAction, PartitionedRateLimiter<string>>
        {
            [RateLimitedAction.Search] = CreateLimiter(value.Search),
            [RateLimitedAction.Download] = CreateLimiter(value.Download),
            [RateLimitedAction.Upload] = CreateLimiter(value.Upload),
            [RateLimitedAction.Process] = CreateLimiter(value.Process)
        };
    }

    /// <summary>
    /// Consumes one permit for <paramref name="action"/> or throws
    /// <see cref="RateLimitExceededException"/> when the caller is over the limit.
    /// </summary>
    public void EnsureAllowed(RateLimitedAction action, UserContextSnapshot caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        if (!_enabled)
        {
            return;
        }

        using var lease = _limiters[action].AttemptAcquire(GetPartitionKey(caller));
        if (lease.IsAcquired)
        {
            return;
        }

        TimeSpan? retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : null;
        throw new RateLimitExceededException(retryAfter);
    }

    public static string GetPartitionKey(UserContextSnapshot caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        if (caller.IsAuthenticated && !string.IsNullOrWhiteSpace(caller.UserId))
        {
            return "user:" + caller.UserId;
        }

        return !string.IsNullOrWhiteSpace(caller.ClientIp)
            ? "ip:" + caller.ClientIp
            : "ws:" + caller.WorkspaceKey;
    }

    public void Dispose()
    {
        foreach (var limiter in _limiters.Values)
        {
            limiter.Dispose();
        }
    }

    private static PartitionedRateLimiter<string> CreateLimiter(RateLimitRule rule)
    {
        var permitLimit = Math.Max(1, rule.PermitLimit);
        var window = TimeSpan.FromSeconds(Math.Max(1, rule.WindowSeconds));

        return PartitionedRateLimiter.Create<string, string>(key =>
            RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = window,
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    }
}

using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Rate limits interactive Blazor actions. These run over the SignalR circuit,
/// so ASP.NET Core's HTTP rate-limiting middleware never sees them.
/// Backed by <see cref="PartitionedRateLimiter"/> token buckets whose shared
/// heartbeat replenishes tokens and evicts idle partitions automatically.
/// </summary>
public sealed class ActionRateLimiter : IDisposable
{
    public const string UnknownIpCallerKey = "ip:unknown";

    private readonly PartitionedRateLimiter<CallerPartitionKey>? _callerLimiter;
    private readonly PartitionedRateLimiter<RateLimitedAction>? _globalLimiter;
    private readonly PartitionedRateLimiter<RateLimitedAction>? _guestGlobalLimiter;

    public ActionRateLimiter(IOptions<RateLimitOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value;
        if (!value.Enabled)
        {
            return;
        }

        _callerLimiter = PartitionedRateLimiter.Create<CallerPartitionKey, CallerPartitionKey>(
            key => RateLimitPartition.GetTokenBucketLimiter(
                key,
                k => CreateBucketOptions(ResolveCallerRule(value, k))));

        _globalLimiter = CreateGlobalLimiter(value, 100);
        _guestGlobalLimiter = CreateGlobalLimiter(value, value.GuestGlobalSharePercent);
    }

    private static PartitionedRateLimiter<RateLimitedAction> CreateGlobalLimiter(RateLimitOptions options, int percent) =>
        PartitionedRateLimiter.Create<RateLimitedAction, RateLimitedAction>(action =>
        {
            var rule = ResolveGlobalRule(options, action);
            return rule is null
                ? RateLimitPartition.GetNoLimiter(action)
                : RateLimitPartition.GetTokenBucketLimiter(action, _ => CreateBucketOptions(new RateLimitRule
                {
                    PermitLimit = Math.Max(1, (int)Math.Ceiling(rule.PermitLimit * (double)percent / 100)),
                    WindowSeconds = rule.WindowSeconds
                }));
        });

    /// <summary>
    /// Consumes one permit for <paramref name="action"/> or throws
    /// <see cref="UserFacingException"/> when the caller or global cap is over the limit.
    /// </summary>
    public void EnsureAllowed(RateLimitedAction action, CurrentUser caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        if (_callerLimiter is null || _globalLimiter is null)
        {
            return;
        }

        var key = new CallerPartitionKey(action, !caller.IsAuthenticated, GetCallerKey(caller));
        Consume(_callerLimiter.AttemptAcquire(key));
        if (key.IsGuest && _guestGlobalLimiter is not null)
        {
            Consume(_guestGlobalLimiter.AttemptAcquire(action));
        }
        Consume(_globalLimiter.AttemptAcquire(action));
    }

    private static void Consume(RateLimitLease lease)
    {
        using (lease)
        {
            if (!lease.IsAcquired)
            {
                throw UserFacingException.RateLimited(lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : null);
            }
        }
    }

    public static string GetCallerKey(CurrentUser caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        if (caller.IsAuthenticated && !string.IsNullOrWhiteSpace(caller.UserId))
        {
            return "user:" + caller.UserId;
        }

        // Collapse missing client IPs into one shared bucket so callers on Unix sockets
        // or misconfigured proxies cannot bypass limits by dropping their guest cookie.
        return !string.IsNullOrWhiteSpace(caller.ClientIp)
            ? "ip:" + caller.ClientIp
            : UnknownIpCallerKey;
    }

    public void Dispose()
    {
        _callerLimiter?.Dispose();
        _guestGlobalLimiter?.Dispose();
        _globalLimiter?.Dispose();
    }

    private static RateLimitRule? ResolveCallerRule(RateLimitOptions options, CallerPartitionKey key) =>
        key.Action switch
        {
            RateLimitedAction.Search when key.IsGuest => options.GuestSearch,
            RateLimitedAction.Search => options.Search,
            RateLimitedAction.Download => options.Download,
            RateLimitedAction.Upload => options.Upload,
            RateLimitedAction.Process => options.Process,
            _ => null
        };

    private static RateLimitRule? ResolveGlobalRule(RateLimitOptions options, RateLimitedAction action) =>
        action switch
        {
            RateLimitedAction.Search => options.GlobalSearch,
            RateLimitedAction.Download => options.GlobalDownload,
            RateLimitedAction.Upload => options.GlobalUpload,
            RateLimitedAction.Process => options.GlobalProcess,
            _ => null
        };

    private static TokenBucketRateLimiterOptions CreateBucketOptions(RateLimitRule? rule)
    {
        var effectiveRule = rule ?? new RateLimitRule { PermitLimit = 1, WindowSeconds = 60 };
        var window = TimeSpan.FromSeconds(Math.Max(1, effectiveRule.WindowSeconds));
        var tokenLimit = Math.Max(1, effectiveRule.PermitLimit);

        // Spread replenishment smoothly across the window (1 token per Window/PermitLimit,
        // floored at 50 ms for high-rate rules) so callers cannot double-burst at window boundaries.
        var periodMs = window.TotalMilliseconds / tokenLimit;
        TimeSpan replenishmentPeriod;
        int tokensPerPeriod;
        if (periodMs >= 50)
        {
            tokensPerPeriod = 1;
            replenishmentPeriod = TimeSpan.FromMilliseconds(periodMs);
        }
        else
        {
            replenishmentPeriod = TimeSpan.FromMilliseconds(50);
            tokensPerPeriod = Math.Max(1, (int)Math.Ceiling(tokenLimit / (window.TotalMilliseconds / 50.0)));
        }

        return new TokenBucketRateLimiterOptions
        {
            TokenLimit = tokenLimit,
            TokensPerPeriod = tokensPerPeriod,
            ReplenishmentPeriod = replenishmentPeriod,
            QueueLimit = 0,
            AutoReplenishment = false
        };
    }

    private readonly record struct CallerPartitionKey(
        RateLimitedAction Action,
        bool IsGuest,
        string CallerKey);
}

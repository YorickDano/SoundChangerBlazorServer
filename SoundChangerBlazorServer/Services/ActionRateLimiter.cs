using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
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
/// Uses token-bucket limiters stored in bounded per-action caches so boundary
/// double-bursts are prevented, RetryAfter is always exact, and idle caller
/// partitions are automatically evicted.
/// </summary>
public sealed class ActionRateLimiter : IDisposable
{
    public const int DefaultMaxPartitionsPerAction = 10_000;

    private readonly bool _enabled;
    private readonly Dictionary<RateLimitedAction, ActionPartitionStore> _stores;

    public ActionRateLimiter(IOptions<RateLimitOptions> options)
        : this(options, DefaultMaxPartitionsPerAction)
    {
    }

    internal ActionRateLimiter(IOptions<RateLimitOptions> options, int maxPartitionsPerAction)
    {
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value;
        _enabled = value.Enabled;

        var partitionCap = Math.Max(1, maxPartitionsPerAction);
        _stores = new Dictionary<RateLimitedAction, ActionPartitionStore>
        {
            [RateLimitedAction.Search] = new(value.Search, partitionCap),
            [RateLimitedAction.Download] = new(value.Download, partitionCap),
            [RateLimitedAction.Upload] = new(value.Upload, partitionCap),
            [RateLimitedAction.Process] = new(value.Process, partitionCap)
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

        var store = _stores[action];
        var partitionKey = GetPartitionKey(caller);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var limiter = store.GetOrCreate(partitionKey);

            try
            {
                using var lease = limiter.AttemptAcquire();
                if (lease.IsAcquired)
                {
                    return;
                }

                TimeSpan? retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : null;
                throw new RateLimitExceededException(retryAfter);
            }
            catch (ObjectDisposedException) when (attempt == 0)
            {
                // Partition was evicted and disposed between lookup and acquire; retry once.
            }
        }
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
        foreach (var store in _stores.Values)
        {
            store.Dispose();
        }
    }

    private sealed class ActionPartitionStore : IDisposable
    {
        private readonly Lock _createLock = new();
        private readonly MemoryCache _cache;
        private readonly int _tokenLimit;
        private readonly int _tokensPerPeriod;
        private readonly TimeSpan _replenishmentPeriod;
        private readonly TimeSpan _slidingExpiration;

        public ActionPartitionStore(RateLimitRule? rule, int maxPartitions)
        {
            var effectiveRule = rule ?? new RateLimitRule { PermitLimit = 1, WindowSeconds = 60 };
            var windowSeconds = Math.Max(1, effectiveRule.WindowSeconds);

            _tokenLimit = Math.Max(1, effectiveRule.PermitLimit);
            var window = TimeSpan.FromSeconds(windowSeconds);

            // Spread replenishment smoothly across the window (1 token per Window/PermitLimit,
            // floored at 50 ms for high-rate rules) so callers cannot double-burst at window boundaries.
            var periodMs = window.TotalMilliseconds / _tokenLimit;
            if (periodMs >= 50)
            {
                _tokensPerPeriod = 1;
                _replenishmentPeriod = TimeSpan.FromMilliseconds(periodMs);
            }
            else
            {
                _replenishmentPeriod = TimeSpan.FromMilliseconds(50);
                _tokensPerPeriod = Math.Max(1, (int)Math.Ceiling(_tokenLimit / (window.TotalMilliseconds / 50.0)));
            }

            _slidingExpiration = window + TimeSpan.FromMinutes(1);
            _cache = new MemoryCache(new MemoryCacheOptions
            {
                SizeLimit = maxPartitions
            });
        }

        public TokenBucketRateLimiter GetOrCreate(string partitionKey)
        {
            if (_cache.TryGetValue(partitionKey, out TokenBucketRateLimiter? existing) && existing is not null)
            {
                return existing;
            }

            lock (_createLock)
            {
                if (_cache.TryGetValue(partitionKey, out existing) && existing is not null)
                {
                    return existing;
                }

                var created = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
                {
                    TokenLimit = _tokenLimit,
                    TokensPerPeriod = _tokensPerPeriod,
                    ReplenishmentPeriod = _replenishmentPeriod,
                    QueueLimit = 0,
                    AutoReplenishment = true
                });

                var entryOptions = new MemoryCacheEntryOptions
                {
                    SlidingExpiration = _slidingExpiration,
                    Size = 1
                };
                entryOptions.RegisterPostEvictionCallback(static (_, value, _, _) =>
                {
                    (value as IDisposable)?.Dispose();
                });

                _cache.Set(partitionKey, created, entryOptions);

                return created;
            }
        }

        public void Dispose() => _cache.Dispose();
    }
}

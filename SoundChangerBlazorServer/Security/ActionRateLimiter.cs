using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Rate limits interactive Blazor actions. These run over the SignalR circuit,
/// so ASP.NET Core's HTTP rate-limiting middleware never sees them.
/// Uses token-bucket limiters stored in bounded per-action caches so boundary
/// double-bursts are prevented, RetryAfter is always exact, and idle caller
/// entries are automatically evicted.
/// </summary>
public sealed class ActionRateLimiter : IDisposable
{
    public const int DefaultMaxCallersPerAction = 10_000;

    private readonly Dictionary<RateLimitedAction, CallerBucketCache>? _caches;
    private readonly CallerBucketCache? _guestSearchCache;

    public ActionRateLimiter(IOptions<RateLimitOptions> options)
        : this(options, DefaultMaxCallersPerAction)
    {
    }

    internal ActionRateLimiter(IOptions<RateLimitOptions> options, int maxCallersPerAction)
    {
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value;
        if (!value.Enabled)
        {
            return;
        }

        var callerCap = Math.Max(1, maxCallersPerAction);
        _caches = new Dictionary<RateLimitedAction, CallerBucketCache>
        {
            [RateLimitedAction.Search] = new(value.Search, callerCap),
            [RateLimitedAction.Download] = new(value.Download, callerCap),
            [RateLimitedAction.Upload] = new(value.Upload, callerCap),
            [RateLimitedAction.Process] = new(value.Process, callerCap)
        };
        _guestSearchCache = new CallerBucketCache(value.GuestSearch, callerCap);
    }

    /// <summary>
    /// Consumes one permit for <paramref name="action"/> or throws
    /// <see cref="RateLimitExceededException"/> when the caller is over the limit.
    /// </summary>
    public void EnsureAllowed(RateLimitedAction action, CurrentUser caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        if (_caches is null)
        {
            return;
        }

        var cache = action == RateLimitedAction.Search && !caller.IsAuthenticated && _guestSearchCache is not null
            ? _guestSearchCache
            : _caches[action];
        var callerKey = GetCallerKey(caller);
        var limiter = cache.GetOrCreate(callerKey);

        limiter.TryReplenish();
        using var lease = limiter.AttemptAcquire();
        if (lease.IsAcquired)
        {
            return;
        }

        TimeSpan? retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : null;
        throw new RateLimitExceededException(retryAfter);
    }

    public static string GetCallerKey(CurrentUser caller)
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
        if (_caches is null)
        {
            return;
        }

        foreach (var cache in _caches.Values)
        {
            cache.Dispose();
        }

        _guestSearchCache?.Dispose();
    }

    private sealed class CallerBucketCache : IDisposable
    {
        private readonly Lock _createLock = new();
        private readonly MemoryCache _cache;
        private readonly int _maxCallers;
        private readonly int _tokenLimit;
        private readonly int _tokensPerPeriod;
        private readonly TimeSpan _replenishmentPeriod;
        private readonly TimeSpan _slidingExpiration;

        public CallerBucketCache(RateLimitRule? rule, int maxCallers)
        {
            var effectiveRule = rule ?? new RateLimitRule { PermitLimit = 1, WindowSeconds = 60 };
            var windowSeconds = Math.Max(1, effectiveRule.WindowSeconds);

            _maxCallers = maxCallers;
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
                SizeLimit = maxCallers
            });
        }

        public TokenBucketRateLimiter GetOrCreate(string callerKey)
        {
            if (_cache.TryGetValue(callerKey, out TokenBucketRateLimiter? existing) && existing is not null)
            {
                return existing;
            }

            lock (_createLock)
            {
                if (_cache.TryGetValue(callerKey, out existing) && existing is not null)
                {
                    return existing;
                }

                if (_cache.Count >= _maxCallers)
                {
                    // Ensure at least one entry is removed even when _maxCallers is small.
                    var compactRatio = Math.Clamp(Math.Max(0.1, 1.0 / _maxCallers + 1e-6), 0.1, 1.0);
                    _cache.Compact(compactRatio);
                }

                // AutoReplenishment = false avoids allocating a Timer per caller and lets us
                // replenish on demand without disposal races when entries are evicted.
                var created = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
                {
                    TokenLimit = _tokenLimit,
                    TokensPerPeriod = _tokensPerPeriod,
                    ReplenishmentPeriod = _replenishmentPeriod,
                    QueueLimit = 0,
                    AutoReplenishment = false
                });

                var entryOptions = new MemoryCacheEntryOptions
                {
                    SlidingExpiration = _slidingExpiration,
                    Size = 1
                };

                _cache.Set(callerKey, created, entryOptions);

                return created;
            }
        }

        public void Dispose() => _cache.Dispose();
    }
}

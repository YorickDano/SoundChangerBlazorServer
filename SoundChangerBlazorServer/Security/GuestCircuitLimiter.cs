using SoundChanger.Core.Options;
using SoundChanger.Core.Services;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Bounds the number of concurrent Blazor Server circuits an anonymous guest
/// client IP may hold open simultaneously.
/// </summary>
public sealed class GuestCircuitLimiter
{
    private const string UnknownClientKey = "unknown";

    private readonly AudioLimitsOptions _limits;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, int> _activeByIp = new(StringComparer.Ordinal);

    public GuestCircuitLimiter(AudioLimitsOptions limits)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
    }

    public int GetActiveCount(string? clientIp)
    {
        var key = NormalizeKey(clientIp);
        lock (_sync)
        {
            return _activeByIp.TryGetValue(key, out var count) ? count : 0;
        }
    }

    public IDisposable Acquire(string? clientIp)
    {
        var key = NormalizeKey(clientIp);
        lock (_sync)
        {
            _activeByIp.TryGetValue(key, out var current);
            if (current >= _limits.MaxGuestCircuitsPerIp)
            {
                throw AudioLimitExceededException.TooManyGuestCircuits();
            }

            _activeByIp[key] = current + 1;
        }

        return new Lease(this, key);
    }

    private void Release(string key)
    {
        lock (_sync)
        {
            if (!_activeByIp.TryGetValue(key, out var current))
            {
                return;
            }

            if (current <= 1)
            {
                _activeByIp.Remove(key);
            }
            else
            {
                _activeByIp[key] = current - 1;
            }
        }
    }

    private static string NormalizeKey(string? clientIp) =>
        string.IsNullOrWhiteSpace(clientIp) ? UnknownClientKey : clientIp.Trim();

    private sealed class Lease(GuestCircuitLimiter owner, string key) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(key);
            }
        }
    }
}

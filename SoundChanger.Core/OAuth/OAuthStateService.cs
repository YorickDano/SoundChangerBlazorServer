using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace SoundChanger.Core.OAuth;

/// <summary>
/// Keeps short-lived OAuth state values so the callback can reject
/// authorization responses that were not started by this application.
/// </summary>
public sealed class OAuthStateService
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _states = new();
    private readonly TimeProvider _timeProvider;

    public OAuthStateService(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public string Create()
    {
        RemoveExpired();

        var state = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                           .TrimEnd('=')
                           .Replace('+', '-')
                           .Replace('/', '_');

        _states[state] = _timeProvider.GetUtcNow().Add(Lifetime);
        return state;
    }

    public bool Validate(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)
            || !_states.TryRemove(state, out var expiresAt))
        {
            return false;
        }

        return expiresAt >= _timeProvider.GetUtcNow();
    }

    private void RemoveExpired()
    {
        var now = _timeProvider.GetUtcNow();

        foreach (var pair in _states)
        {
            if (pair.Value < now)
            {
                _states.TryRemove(pair.Key, out _);
            }
        }
    }
}

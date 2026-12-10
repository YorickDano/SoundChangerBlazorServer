using Microsoft.AspNetCore.Components.Authorization;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Scoped identity bridge for Blazor Server circuits. Reads claims captured at
/// circuit start via <see cref="AuthenticationStateProvider"/> instead of
/// touching <c>IHttpContextAccessor</c>.
/// </summary>
public sealed class CircuitUserContext : IUserContext
{
    private readonly AuthenticationStateProvider _authenticationStateProvider;
    private readonly Lock _sync = new();
    private UserContextSnapshot? _snapshot;

    public CircuitUserContext(AuthenticationStateProvider authenticationStateProvider)
    {
        _authenticationStateProvider = authenticationStateProvider
            ?? throw new ArgumentNullException(nameof(authenticationStateProvider));
    }

    public UserContextSnapshot Current
    {
        get
        {
            lock (_sync)
            {
                if (_snapshot is not null)
                {
                    return _snapshot;
                }
            }

            // Blazor Server's ServerAuthenticationStateProvider returns an already-completed
            // Task populated at circuit start. Read it without blocking; refuse sync-over-async
            // if a custom provider returns an incomplete Task before EnsureInitializedAsync().
            var authStateTask = _authenticationStateProvider.GetAuthenticationStateAsync();
            if (!authStateTask.IsCompleted)
            {
                throw new InvalidOperationException(
                    "CircuitUserContext has not been initialized yet. Await EnsureInitializedAsync() before accessing Current.");
            }

            var resolved = UserContextClaimsReader.FromPrincipalOrFallback(
                authStateTask.GetAwaiter().GetResult().User);

            lock (_sync)
            {
                _snapshot ??= resolved;
                return _snapshot;
            }
        }
    }

    public async Task<UserContextSnapshot> EnsureInitializedAsync()
    {
        lock (_sync)
        {
            if (_snapshot is not null)
            {
                return _snapshot;
            }
        }

        var authState = await _authenticationStateProvider
            .GetAuthenticationStateAsync()
            .ConfigureAwait(false);
        var resolved = UserContextClaimsReader.FromPrincipalOrFallback(authState.User);

        lock (_sync)
        {
            _snapshot ??= resolved;
            return _snapshot;
        }
    }
}

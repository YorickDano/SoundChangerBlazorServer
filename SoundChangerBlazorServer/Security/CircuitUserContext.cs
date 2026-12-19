using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Scoped identity bridge for Blazor Server circuits. Reads claims captured at
/// circuit start via <see cref="AuthenticationStateProvider"/> instead of
/// touching <c>IHttpContextAccessor</c>.
/// </summary>
// Sign-in and sign-out always perform full HTTP redirects that start a new circuit,
// so AuthenticationStateProvider.AuthenticationStateChanged is never raised mid-circuit.
#pragma warning disable BL0013
public sealed class CircuitUserContext : IUserContext
{
    private readonly AuthenticationStateProvider _authenticationStateProvider;
    private readonly Lock _sync = new();
    private CurrentUser? _currentUser;
    private bool _cookiesUnavailable;

    public CircuitUserContext(AuthenticationStateProvider authenticationStateProvider)
    {
        _authenticationStateProvider = authenticationStateProvider
            ?? throw new ArgumentNullException(nameof(authenticationStateProvider));
    }

    public CurrentUser Current
    {
        get
        {
            lock (_sync)
            {
                if (_currentUser is not null)
                {
                    return _currentUser;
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

            return CacheFromPrincipal(authStateTask.GetAwaiter().GetResult().User);
        }
    }

    public bool CookiesUnavailable
    {
        get
        {
            _ = Current;
            return _cookiesUnavailable;
        }
    }

    public async Task<CurrentUser> EnsureInitializedAsync()
    {
        lock (_sync)
        {
            if (_currentUser is not null)
            {
                return _currentUser;
            }
        }

        var authState = await _authenticationStateProvider
            .GetAuthenticationStateAsync()
            .ConfigureAwait(false);
        return CacheFromPrincipal(authState.User);
    }

    private CurrentUser CacheFromPrincipal(ClaimsPrincipal? principal)
    {
        var resolved = CurrentUserClaims.ReadOrCreateGuest(principal);
        var cookiesUnavailable = CurrentUserClaims.AreCookiesUnavailable(principal);

        lock (_sync)
        {
            if (_currentUser is null)
            {
                _currentUser = resolved;
                _cookiesUnavailable = cookiesUnavailable;
            }

            return _currentUser;
        }
    }
}

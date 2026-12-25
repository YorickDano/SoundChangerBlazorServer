using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Scoped identity bridge for Blazor Server circuits. Reads claims captured at
/// circuit start via <see cref="AuthenticationStateProvider"/> instead of
/// touching <c>IHttpContextAccessor</c>.
/// </summary>
// Identity is revalidated every 2 minutes; on session end SessionEnded notifies the layout to force-reload.
#pragma warning disable BL0013
public sealed class CircuitUserContext : IUserContext, IDisposable
{
    private readonly AuthenticationStateProvider _authenticationStateProvider;
    private readonly Lock _sync = new();
    private CurrentUser? _currentUser;
    private bool _cookiesUnavailable;
    private bool _disposed;
    private volatile bool _sessionEnded;

    public CircuitUserContext(AuthenticationStateProvider authenticationStateProvider)
    {
        _authenticationStateProvider = authenticationStateProvider
            ?? throw new ArgumentNullException(nameof(authenticationStateProvider));
        _authenticationStateProvider.AuthenticationStateChanged += HandleAuthenticationStateChanged;
    }

    public event Action? SessionEnded;

    public bool HasSessionEnded => _sessionEnded;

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

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _authenticationStateProvider.AuthenticationStateChanged -= HandleAuthenticationStateChanged;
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

    private void HandleAuthenticationStateChanged(Task<AuthenticationState> task) =>
        _ = ObserveAuthenticationStateChangeAsync(task);

    private async Task ObserveAuthenticationStateChangeAsync(Task<AuthenticationState> task)
    {
        CurrentUser? updated;
        try
        {
            var state = await task.ConfigureAwait(false);
            updated = CurrentUserClaims.TryRead(state.User);
        }
        catch
        {
            // A failed refresh cannot establish continuity of an authenticated session.
            updated = null;
        }

        lock (_sync)
        {
            if (_disposed || _sessionEnded || _currentUser is not { IsAuthenticated: true } previous)
            {
                return;
            }

            if (updated is { IsAuthenticated: true }
                && string.Equals(previous.UserId, updated.UserId, StringComparison.Ordinal))
            {
                return;
            }

            // The scoped workspace belongs to the previous account. Only a new circuit may resume.
            _sessionEnded = true;
            _currentUser = CurrentUserClaims.ReadOrCreateGuest(null);
        }

        var handlers = SessionEnded;
        if (handlers is null)
        {
            return;
        }

        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch
            {
                // A disconnected listener must not prevent other listeners from running.
            }
        }
    }
}

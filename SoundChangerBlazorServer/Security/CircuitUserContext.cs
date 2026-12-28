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
    private sealed record Identity(CurrentUser User, bool CookiesUnavailable);
    private Identity? _identity;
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

    public CurrentUser Current => GetIdentity().User;
    public bool CookiesUnavailable => GetIdentity().CookiesUnavailable;

    private Identity GetIdentity()
    {
        if (Volatile.Read(ref _identity) is { } cached)
        {
            return cached;
        }

        var task = _authenticationStateProvider.GetAuthenticationStateAsync();
        if (!task.IsCompleted)
        {
            throw new InvalidOperationException(
                "CircuitUserContext has not been initialized yet. Await EnsureInitializedAsync() before accessing Current.");
        }

        return Cache(task.GetAwaiter().GetResult().User);
    }

    public async Task<CurrentUser> EnsureInitializedAsync()
    {
        if (Volatile.Read(ref _identity) is { } cached)
        {
            return cached.User;
        }

        var authState = await _authenticationStateProvider.GetAuthenticationStateAsync().ConfigureAwait(false);
        return Cache(authState.User).User;
    }

    private Identity Cache(ClaimsPrincipal principal)
    {
        var identity = new Identity(CurrentUserClaims.ReadOrCreateGuest(principal),
            CurrentUserClaims.AreCookiesUnavailable(principal));
        return Interlocked.CompareExchange(ref _identity, identity, null) ?? identity;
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
            if (_disposed || _sessionEnded || Volatile.Read(ref _identity)?.User is not { IsAuthenticated: true } previous)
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
            Volatile.Write(ref _identity, new Identity(CurrentUserClaims.ReadOrCreateGuest(null), false));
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

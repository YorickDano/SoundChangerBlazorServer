using Microsoft.AspNetCore.Components.Authorization;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Scoped identity bridge for Blazor Server circuits. Reads claims captured at
/// circuit start via <see cref="AuthenticationStateProvider"/> instead of
/// touching <c>IHttpContextAccessor</c>.
/// </summary>
public sealed class CircuitUserContext : IUserContext, IDisposable
{
    private readonly AuthenticationStateProvider _authenticationStateProvider;
    private readonly Lock _sync = new();
    private CurrentUser? _currentUser;

    public CircuitUserContext(AuthenticationStateProvider authenticationStateProvider)
    {
        _authenticationStateProvider = authenticationStateProvider
            ?? throw new ArgumentNullException(nameof(authenticationStateProvider));
        _authenticationStateProvider.AuthenticationStateChanged += OnAuthenticationStateChanged;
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

            var resolved = CurrentUserClaims.ReadOrCreateGuest(
                authStateTask.GetAwaiter().GetResult().User);

            lock (_sync)
            {
                _currentUser ??= resolved;
                return _currentUser;
            }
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
        var resolved = CurrentUserClaims.ReadOrCreateGuest(authState.User);

        lock (_sync)
        {
            _currentUser ??= resolved;
            return _currentUser;
        }
    }

    public void Dispose() =>
        _authenticationStateProvider.AuthenticationStateChanged -= OnAuthenticationStateChanged;

    private void OnAuthenticationStateChanged(Task<AuthenticationState> authStateTask)
    {
        lock (_sync)
        {
            _currentUser = null;
        }
    }
}

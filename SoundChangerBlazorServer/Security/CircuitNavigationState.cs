using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Tracks whether the current Blazor circuit has already completed an in-app navigation.
/// Direct/external deep links arrive on initial circuit load before any <see cref="NavigationManager.LocationChanged"/> event.
/// </summary>
public sealed class CircuitNavigationState : IDisposable
{
    private readonly NavigationManager _navigationManager;
    private bool _disposed;

    public CircuitNavigationState(NavigationManager navigationManager)
    {
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _navigationManager.LocationChanged += HandleLocationChanged;
    }

    public bool HasNavigatedInCircuit { get; private set; }

    private void HandleLocationChanged(object? sender, LocationChangedEventArgs e) =>
        HasNavigatedInCircuit = true;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _navigationManager.LocationChanged -= HandleLocationChanged;
    }
}

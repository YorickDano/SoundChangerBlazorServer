using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using SoundChangerBlazorServer.ViewModels;

namespace SoundChangerBlazorServer.Shared;

/// <summary>
/// Base page that owns one <see cref="PageViewModel"/>: creates it on initialization,
/// re-renders on <see cref="PageViewModel.StateChanged"/>, and disposes it on teardown.
/// </summary>
public abstract class ViewModelPage<TViewModel> : ComponentBase, IAsyncDisposable
    where TViewModel : PageViewModel
{
    private bool _disposed;

    [Inject]
    private IServiceProvider Services { get; set; } = default!;

    protected TViewModel ViewModel { get; private set; } = default!;

    protected bool IsDisposed => _disposed;

    protected override void OnInitialized()
    {
        ViewModel = ActivatorUtilities.CreateInstance<TViewModel>(Services);
        ViewModel.StateChanged += OnViewModelStateChanged;
    }

    private void OnViewModelStateChanged()
    {
        if (_disposed)
        {
            return;
        }

        _ = InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            ViewModel.SyncFromLibrary();
            StateHasChanged();
        });
    }

    protected virtual ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (ViewModel is not null)
        {
            ViewModel.StateChanged -= OnViewModelStateChanged;
        }

        try
        {
            await DisposeAsyncCore();
        }
        finally
        {
            ViewModel?.Dispose();
        }
    }
}

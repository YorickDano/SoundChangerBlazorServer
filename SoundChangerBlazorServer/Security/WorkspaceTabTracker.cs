using Microsoft.AspNetCore.Components.Server.Circuits;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Tracks open Blazor Server tabs against their <see cref="IUserWorkspace"/>
/// so background cleanup never removes a workspace with an active tab.
/// </summary>
public sealed class WorkspaceTabTracker : CircuitHandler, IDisposable
{
    private readonly CircuitUserContext _userContext;
    private readonly IUserWorkspaceManager _workspaceManager;
    private IUserWorkspace? _workspace;
    private int _released;

    public WorkspaceTabTracker(
        CircuitUserContext userContext,
        IUserWorkspaceManager workspaceManager)
    {
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _workspaceManager = workspaceManager ?? throw new ArgumentNullException(nameof(workspaceManager));
    }

    public override async Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        var user = await _userContext.EnsureInitializedAsync().ConfigureAwait(false);
        var workspace = _workspaceManager.GetOrCreate(user.WorkspaceKey);
        workspace.OnTabOpened();
        _workspace = workspace;
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        ReleaseTab();
        return Task.CompletedTask;
    }

    public void Dispose() => ReleaseTab();

    private void ReleaseTab()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _workspace?.OnTabClosed();
            _workspace = null;
        }
    }
}

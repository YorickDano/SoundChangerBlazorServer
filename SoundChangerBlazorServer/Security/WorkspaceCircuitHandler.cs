using Microsoft.AspNetCore.Components.Server.Circuits;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Tracks open Blazor Server circuits against their <see cref="IUserWorkspace"/>
/// so background idle eviction never removes a workspace with an active tab.
/// </summary>
public sealed class WorkspaceCircuitHandler : CircuitHandler, IDisposable
{
    private readonly CircuitUserContext _userContext;
    private readonly IUserWorkspaceManager _workspaceManager;
    private IUserWorkspace? _leasedWorkspace;
    private int _released;

    public WorkspaceCircuitHandler(
        CircuitUserContext userContext,
        IUserWorkspaceManager workspaceManager)
    {
        _userContext = userContext ?? throw new ArgumentNullException(nameof(userContext));
        _workspaceManager = workspaceManager ?? throw new ArgumentNullException(nameof(workspaceManager));
    }

    public override async Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        var snapshot = await _userContext.EnsureInitializedAsync().ConfigureAwait(false);
        var workspace = _workspaceManager.GetOrCreate(snapshot.WorkspaceKey);
        workspace.EnterCircuit();
        _leasedWorkspace = workspace;
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        ReleaseLease();
        return Task.CompletedTask;
    }

    public void Dispose() => ReleaseLease();

    private void ReleaseLease()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _leasedWorkspace?.ExitCircuit();
            _leasedWorkspace = null;
        }
    }
}

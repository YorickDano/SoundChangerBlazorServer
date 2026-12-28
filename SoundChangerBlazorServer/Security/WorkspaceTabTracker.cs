using Microsoft.AspNetCore.Components.Server.Circuits;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public sealed class WorkspaceTabTracker(
    CircuitUserContext userContext,
    IServiceProvider services,
    CircuitLimiter limiter,
    CircuitAdmission admission,
    AudioLimitsOptions limits) : CircuitHandler, IDisposable
{
    private IUserWorkspace? _workspace;
    private IDisposable? _tab;
    private IDisposable? _circuitLease;
    private int _released;

    public override async Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        var user = await userContext.EnsureInitializedAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _released) != 0 || admission.IsRejected)
        {
            return;
        }

        var workspaceBucket = ("ws:" + user.WorkspaceKey, limits.MaxCircuitsPerWorkspace);
        (string, int)[] buckets = user.IsAuthenticated
            ? [workspaceBucket]
            : [("ip:" + ClientKey.For(user.ClientIp), limits.MaxGuestCircuitsPerIp), workspaceBucket];
        if (!limiter.TryAcquire(buckets, out var lease))
        {
            admission.Reject(user.IsAuthenticated
                ? UserFacingException.TooManyCircuits().Message
                : UserFacingException.TooManyGuestCircuits().Message);
            return;
        }

        try
        {
            // Resolve only after admission, from the same circuit scope as the components.
            var workspace = admission.ResolveWorkspace(services);
            if (workspace is null)
            {
                return;
            }

            Volatile.Write(ref _tab, workspace.OpenTab());
            Volatile.Write(ref _workspace, workspace);
            Volatile.Write(ref _circuitLease, lease);
            lease = null;
        }
        catch (UserFacingException ex)
        {
            admission.Reject(ex.Message);
        }
        finally
        {
            lease?.Dispose();
        }

        if (Volatile.Read(ref _released) != 0)
        {
            ReleaseTab();
        }
    }

    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
        Func<CircuitInboundActivityContext, Task> next) => context =>
    {
        if (userContext.HasSessionEnded)
        {
            return Task.CompletedTask;
        }

        Volatile.Read(ref _workspace)?.MarkActive();
        return next(context);
    };

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        ReleaseTab();
        return Task.CompletedTask;
    }

    public void Dispose() => ReleaseTab();

    private void ReleaseTab()
    {
        Volatile.Write(ref _released, 1);
        Volatile.Write(ref _workspace, null);
        Interlocked.Exchange(ref _tab, null)?.Dispose();
        Interlocked.Exchange(ref _circuitLease, null)?.Dispose();
    }
}

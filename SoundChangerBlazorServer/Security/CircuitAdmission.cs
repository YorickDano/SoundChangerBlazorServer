using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public sealed class CircuitAdmission
{
    public string? RejectionMessage { get; private set; }
    public bool IsRejected => RejectionMessage is not null;
    public void Reject(string message) => RejectionMessage ??= message;

    public IUserWorkspace? ResolveWorkspace(IServiceProvider services)
    {
        if (IsRejected)
        {
            return null;
        }

        try
        {
            return services.GetRequiredService<IUserWorkspace>();
        }
        catch (UserFacingException ex)
        {
            Reject(ex.Message);
            return null;
        }
    }

    public static string RetentionText(IUserWorkspace workspace, bool signedIn, WorkspaceOptions settings) =>
        signedIn
            ? $"Files are removed after {settings.UserIdleTimeout.TotalHours:0.##} h without activity, when server storage is full, and on every server restart."
            : $"Guest files are kept up to {workspace.Limits.GuestMaxLifetime.TotalHours:0.##} h and removed after {settings.GuestIdleTimeout.TotalHours:0.##} h without activity.";
}

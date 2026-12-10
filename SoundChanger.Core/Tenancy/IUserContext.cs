namespace SoundChanger.Core.Tenancy;

public interface IUserContext
{
    UserContextSnapshot Current { get; }

    string WorkspaceKey => Current.WorkspaceKey;

    string? UserId => Current.UserId;

    bool IsAuthenticated => Current.IsAuthenticated;
}

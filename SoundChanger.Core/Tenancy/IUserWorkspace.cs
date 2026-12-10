using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Core.Tenancy;

public interface IUserWorkspace : IDisposable
{
    string WorkspaceKey { get; }

    string RootPath { get; }

    IAudioService AudioService { get; }

    bool IsGuest { get; }

    DateTimeOffset LastAccessedUtc { get; }

    int ActiveCircuits { get; }

    void Touch();

    void EnterCircuit();

    void ExitCircuit();

    string ReserveUniqueFileName(
        string baseName,
        Func<string, bool>? isPathInUse,
        params string[] extensions);

    void ReleaseReservedPaths(params string[] paths);
}

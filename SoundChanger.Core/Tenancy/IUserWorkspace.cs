using SoundChanger.Core.Jobs;
using SoundChanger.Core.Options;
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

    AudioLimitsOptions Limits { get; }

    /// <summary>Disk quota for this workspace in bytes.</summary>
    long QuotaBytes { get; }

    /// <summary>State of this workspace's current audio job, for UI status.</summary>
    AudioJobState JobState { get; }

    /// <summary>Raised (on any thread) when <see cref="JobState"/> changes.</summary>
    event Action? JobStateChanged;

    void Touch();

    void EnterCircuit();

    void ExitCircuit();

    string ReserveUniqueFileName(
        string baseName,
        Func<string, bool>? isPathInUse,
        params string[] extensions);

    void ReleaseReservedPaths(params string[] paths);

    /// <summary>Bytes currently stored on disk under <see cref="RootPath"/>.</summary>
    long GetUsedBytes();

    /// <summary>
    /// Throws <see cref="Services.AudioLimitExceededException"/> when writing
    /// <paramref name="additionalBytes"/> more would exceed the quota. Call with
    /// zero after a write to verify the workspace is still within its quota.
    /// </summary>
    void EnsureCapacity(long additionalBytes);

    /// <summary>
    /// Runs expensive audio work through the shared job scheduler (bounded
    /// global concurrency, one job per workspace) and tracks <see cref="JobState"/>.
    /// </summary>
    Task<T> RunJobAsync<T>(
        AudioJobKind kind,
        Func<CancellationToken, Task<T>> job,
        CancellationToken cancellationToken = default);
}

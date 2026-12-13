using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Services.Interfaces;

public interface IAudioCleaner
{
    Task CleanOnStartupAsync(CancellationToken cancellationToken = default);

    FileCleanupResult DeleteExpiredTempFiles(CancellationToken cancellationToken = default);
}

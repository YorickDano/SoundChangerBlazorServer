using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Options;
using SoundChangerBlazorServer.Services.Interfaces;

namespace SoundChangerBlazorServer.Services;

public sealed class ClearService : IClearService
{
    private readonly AudioStorageOptions _storageOptions;
    private readonly ILogger<ClearService> _logger;

    public ClearService(
        AudioStorageOptions storageOptions,
        ILogger<ClearService>? logger = null)
    {
        _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(storageOptions));
        _logger = logger ?? NullLogger<ClearService>.Instance;
    }

    public Task ClearFiles()
    {
        return Task.Run(() =>
        {
            Directory.CreateDirectory(_storageOptions.RootPath);

            var directoryInfo = new DirectoryInfo(_storageOptions.RootPath);

            foreach (var file in directoryInfo.EnumerateFiles())
            {
                try
                {
                    file.Delete();
                }
                catch (IOException ex)
                {
                    _logger.LogDebug(ex, "Could not remove audio workspace file '{FilePath}'.", file.FullName);
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning(ex, "Permission denied while removing audio workspace file '{FilePath}'.", file.FullName);
                }
            }

            foreach (var subdirectory in directoryInfo.EnumerateDirectories())
            {
                try
                {
                    subdirectory.Delete(recursive: true);
                }
                catch (IOException ex)
                {
                    _logger.LogDebug(ex, "Could not remove audio workspace directory '{DirectoryPath}'.", subdirectory.FullName);
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning(ex, "Permission denied while removing audio workspace directory '{DirectoryPath}'.", subdirectory.FullName);
                }
            }
        });
    }
}

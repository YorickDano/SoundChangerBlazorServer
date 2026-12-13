using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Services.Interfaces;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Cleans workspace audio files on server startup and deletes expired
/// <c>soundchanger-*.wav</c> temporary files from the system temp directory.
/// </summary>
public sealed class AudioCleaner : IAudioCleaner
{
    public const string TempWavSearchPattern = "soundchanger-*.wav";

    private readonly AudioStorageOptions _storageOptions;
    private readonly AudioLimitsOptions _limits;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AudioCleaner> _logger;
    private readonly string _tempDirectory;

    public AudioCleaner(
        AudioStorageOptions storageOptions,
        AudioLimitsOptions? limits = null,
        TimeProvider? timeProvider = null,
        ILogger<AudioCleaner>? logger = null,
        string? tempDirectory = null)
    {
        _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(storageOptions));
        _limits = limits ?? new AudioLimitsOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<AudioCleaner>.Instance;
        _tempDirectory = string.IsNullOrWhiteSpace(tempDirectory) ? Path.GetTempPath() : tempDirectory;
    }

    public Task CleanOnStartupAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            Directory.CreateDirectory(_storageOptions.RootPath);

            var directoryInfo = new DirectoryInfo(_storageOptions.RootPath);

            foreach (var file in directoryInfo.EnumerateFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();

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
                cancellationToken.ThrowIfCancellationRequested();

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

            var cleanedTemp = DeleteExpiredTempFiles(cancellationToken);
            if (cleanedTemp.FilesRemoved > 0)
            {
                _logger.LogInformation(
                    "Startup cleanup removed {Count} expired temp WAV file(s), freeing {Megabytes:F2} MB.",
                    cleanedTemp.FilesRemoved,
                    cleanedTemp.BytesFreed / 1024.0 / 1024.0);
            }
        }, cancellationToken);
    }

    public FileCleanupResult DeleteExpiredTempFiles(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_tempDirectory) || !Directory.Exists(_tempDirectory))
        {
            return default;
        }

        var cutoffUtc = StorageFileHelper.GetAgeCutoffUtc(
            _timeProvider.GetUtcNow().UtcDateTime,
            _limits.TempFileMaxAge);

        var removed = 0;
        long freed = 0;

        try
        {
            foreach (var file in new DirectoryInfo(_tempDirectory).EnumerateFiles(TempWavSearchPattern))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (file.LastWriteTimeUtc > cutoffUtc)
                {
                    continue;
                }

                if (StorageFileHelper.TryDeleteFile(file, out var length))
                {
                    removed++;
                    freed += length;
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Permission denied while scanning temp directory '{TempDirectory}'.", _tempDirectory);
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "I/O error while scanning temp directory '{TempDirectory}'.", _tempDirectory);
        }

        return new FileCleanupResult(removed, freed);
    }
}

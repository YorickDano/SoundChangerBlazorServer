using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Sweeps orphaned <c>soundchanger-*.wav</c> temporary files left in the system
/// temp directory after crashes or forced restarts, respecting
/// <see cref="AudioLimitsOptions.TempFileMaxAge"/> (<c>ProcessingTimeout * 2</c>).
/// </summary>
public sealed class TempAudioFileSweeper
{
    public const string TempWaveSearchPattern = "soundchanger-*.wav";

    private readonly AudioLimitsOptions _limits;
    private readonly TimeProvider _timeProvider;
    private readonly string _tempDirectory;

    public TempAudioFileSweeper(
        AudioLimitsOptions limits,
        TimeProvider? timeProvider = null,
        string? tempDirectory = null)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tempDirectory = string.IsNullOrWhiteSpace(tempDirectory) ? Path.GetTempPath() : tempDirectory;
    }

    public WorkspaceSweepResult SweepOrphanedTempWavs()
    {
        if (string.IsNullOrWhiteSpace(_tempDirectory) || !Directory.Exists(_tempDirectory))
        {
            return default;
        }

        var cutoffUtc = DirectoryStorageUtils.ComputeCutoffUtc(
            _timeProvider.GetUtcNow().UtcDateTime,
            _limits.TempFileMaxAge);

        var removed = 0;
        long freed = 0;

        try
        {
            foreach (var file in new DirectoryInfo(_tempDirectory).EnumerateFiles(TempWaveSearchPattern))
            {
                if (file.LastWriteTimeUtc > cutoffUtc)
                {
                    continue;
                }

                if (DirectoryStorageUtils.TryDeleteFileWithSize(file, out var length))
                {
                    removed++;
                    freed += length;
                }
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
        }

        return new WorkspaceSweepResult(removed, freed);
    }
}

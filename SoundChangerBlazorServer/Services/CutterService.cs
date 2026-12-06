using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

public sealed record CutterPageState(
    AudioFile? CurrentFile,
    IReadOnlyList<AudioFile> Cutters,
    string? Error);

/// <summary>
/// Application logic for loading, creating, and deleting cut fragments. The
/// component only forwards user actions and renders the returned state.
/// </summary>
public sealed class CutterService
{
    private static readonly HashSet<string> SupportedAudioExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav" };

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly IAudioService _audioService;
    private readonly AudioStorageOptions _storageOptions;
    private readonly ILogger<CutterService> _logger;
    private readonly Lock _reservationLock = new();
    private readonly HashSet<string> _reservedPaths = new(PathComparer);

    public CutterService(
        IAudioService audioService,
        AudioStorageOptions storageOptions,
        ILogger<CutterService>? logger = null)
    {
        _audioService = audioService ?? throw new ArgumentNullException(nameof(audioService));
        _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(storageOptions));
        _logger = logger ?? NullLogger<CutterService>.Instance;
    }

    public async Task<CutterPageState> LoadAsync(CancellationToken cancellationToken = default)
    {
        var currentFile = _audioService.GetCurrentFile();

        if (!currentFile.Created || string.IsNullOrEmpty(currentFile.FilePath) || !File.Exists(currentFile.FilePath))
        {
            return new CutterPageState(
                null,
                [],
                "Open an audio file on the main page before using the cutter.");
        }

        var snapshot = await CreateSnapshotAsync(currentFile, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return new CutterPageState(
                null,
                [],
                "Could not read the current audio file.");
        }

        try
        {
            var cutters = await Task.Run(async () =>
            {
                var files = await FileUtils.GetAllFilesContains(_storageOptions.RootPath, "Cutter")
                    .ConfigureAwait(false);

                return files
                    .Where(path => SupportedAudioExtensions.Contains(Path.GetExtension(path)))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Select(CreateCutAudioFile)
                    .ToList();
            }, cancellationToken).ConfigureAwait(false);

            return new CutterPageState(snapshot, cutters, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load existing cut files from '{RootPath}'.", _storageOptions.RootPath);
            return new CutterPageState(
                snapshot,
                [],
                "Could not load the previously created cuts.");
        }
    }

    public async Task<AudioFile?> LoadSnapshotAsync(AudioFile source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (!source.Created || string.IsNullOrEmpty(source.FilePath) || !File.Exists(source.FilePath))
        {
            return null;
        }

        return await CreateSnapshotAsync(source, cancellationToken).ConfigureAwait(false);
    }

    public Task<AudioFile> CutAsync(
        AudioFile source,
        double startSeconds,
        double endSeconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var settings = new AudioCutSettings
        {
            StartSeconds = startSeconds,
            EndSeconds = endSeconds,
            Mode = AudioCutMode.KeepSelection,
            OutputFormat = source.IsMp3 ? AudioOutputFormat.Mp3 : AudioOutputFormat.Wav,
            Mp3Bitrate = AudioProcessor.DefaultMp3Bitrate
        };

        return CutAsync(source, settings, cancellationToken);
    }

    public async Task<AudioFile> CutAsync(
        AudioFile source,
        AudioCutSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(settings);

        var normalized = new AudioCutSettings
        {
            StartSeconds = Math.Round(Math.Max(0, settings.StartSeconds), 3),
            EndSeconds = Math.Round(Math.Max(0, settings.EndSeconds), 3),
            Mode = settings.Mode,
            FadeInSeconds = Math.Round(Math.Clamp(settings.FadeInSeconds, 0, AudioCutSampleProvider.MaxFadeSeconds), 2),
            FadeOutSeconds = Math.Round(Math.Clamp(settings.FadeOutSeconds, 0, AudioCutSampleProvider.MaxFadeSeconds), 2),
            CrossfadeSeconds = settings.Mode == AudioCutMode.RemoveSelection
                ? Math.Round(Math.Clamp(settings.CrossfadeSeconds, 0, AudioCutSampleProvider.MaxCrossfadeSeconds), 2)
                : 0,
            OutputFormat = settings.OutputFormat,
            Mp3Bitrate = Math.Clamp(settings.Mp3Bitrate, AudioProcessor.MinMp3Bitrate, AudioProcessor.MaxMp3Bitrate)
        };

        var cutter = new AudioFile();
        source.CopyTo(cutter);

        var modeLabel = normalized.Mode == AudioCutMode.RemoveSelection ? "Cut Out" : "Trimmed";
        cutter.Title = $"{source.Title} ({modeLabel})";
        cutter.FileName = AudioFileName.ForCut(source.Title, normalized);
        cutter.Extension = normalized.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav";
        cutter.WWWRootPath = _storageOptions.RootPath;
        ReserveUniqueFileName(cutter);

        try
        {
            await AudioProcessor.CutAsync(
                source.FilePath,
                cutter.FilePath,
                normalized,
                cancellationToken).ConfigureAwait(false);

            cutter.Size = new FileInfo(cutter.FilePath).Length;
            cutter.Duration = await Task.Run(
                () => AudioProcessor.GetDuration(cutter.FilePath),
                cancellationToken).ConfigureAwait(false);
            cutter.Created = true;
            cutter.IsChanged = true;

            return cutter;
        }
        finally
        {
            ReleaseReservedPath(cutter.FilePath);
        }
    }

    public async Task<bool> DeleteCutAsync(AudioFile cut, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cut);

        if (string.IsNullOrWhiteSpace(cut.FilePath))
        {
            return false;
        }

        var fullRoot = Path.GetFullPath(_storageOptions.RootPath);
        var fullTarget = Path.GetFullPath(cut.FilePath);
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        if (!fullTarget.StartsWith(rootWithSep, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal))
        {
            _logger.LogWarning("Refused to delete file outside audio storage root: '{FilePath}'.", fullTarget);
            return false;
        }

        await Task.Run(() =>
        {
            if (File.Exists(fullTarget))
            {
                File.Delete(fullTarget);
            }
        }, cancellationToken).ConfigureAwait(false);

        return true;
    }

    private async Task<AudioFile?> CreateSnapshotAsync(AudioFile source, CancellationToken cancellationToken)
    {
        // Work with a snapshot so probing duration never mutates shared library state.
        var snapshot = new AudioFile();
        source.CopyTo(snapshot);
        snapshot.Id = source.Id;

        if (snapshot.Size <= 0 && File.Exists(snapshot.FilePath))
        {
            snapshot.Size = new FileInfo(snapshot.FilePath).Length;
        }

        if (snapshot.Duration <= TimeSpan.Zero)
        {
            try
            {
                snapshot.Duration = await Task.Run(
                    () => AudioProcessor.GetDuration(snapshot.FilePath),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read duration of '{FilePath}' for cutter.", snapshot.FilePath);
                return null;
            }
        }

        return snapshot;
    }

    private AudioFile CreateCutAudioFile(string path)
    {
        var file = AudioFile.Init(path, _storageOptions.RootPath);
        file.Size = new FileInfo(path).Length;

        try
        {
            file.Duration = AudioProcessor.GetDuration(path);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read duration for cut file '{FilePath}'.", path);
        }

        return file;
    }

    private void ReserveUniqueFileName(AudioFile file)
    {
        lock (_reservationLock)
        {
            var baseName = file.FileName;
            var suffix = 1;

            while (File.Exists(file.FilePath) || _reservedPaths.Contains(file.FilePath))
            {
                suffix++;
                file.FileName = $"{baseName}_{suffix}";
            }

            _reservedPaths.Add(file.FilePath);
        }
    }

    private void ReleaseReservedPath(string filePath)
    {
        lock (_reservationLock)
        {
            _reservedPaths.Remove(filePath);
        }
    }
}

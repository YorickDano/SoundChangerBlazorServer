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
/// Application logic for loading and creating cut fragments. The component
/// only forwards user actions and renders the returned state.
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

        // Work with a snapshot so probing duration never mutates shared library state.
        var snapshot = new AudioFile();
        currentFile.CopyTo(snapshot);
        snapshot.Id = currentFile.Id;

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
                return new CutterPageState(
                    null,
                    [],
                    "Could not read the current audio file.");
            }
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

    public async Task<AudioFile> CutAsync(
        AudioFile source,
        double startSeconds,
        double endSeconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var cutter = new AudioFile();
        source.CopyTo(cutter);
        cutter.Title = $"{source.Title} Cutter";
        cutter.FileName = AudioFileName.ForCut(source.Title, startSeconds, endSeconds);
        cutter.Extension = source.IsMp3 ? ".mp3" : ".wav";
        ReserveUniqueFileName(cutter);

        try
        {
            await AudioProcessor.CutAsync(
                source.FilePath,
                cutter.FilePath,
                startSeconds,
                endSeconds,
                cancellationToken: cancellationToken).ConfigureAwait(false);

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

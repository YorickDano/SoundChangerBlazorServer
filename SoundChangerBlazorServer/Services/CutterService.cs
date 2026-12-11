using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

public sealed record CutterPageState(
    AudioFile? CurrentFile,
    IReadOnlyList<AudioFile> Cutters,
    string? Error);

/// <summary>
/// Application logic for loading, creating, and deleting cut fragments within
/// the caller's isolated workspace.
/// </summary>
public sealed class CutterService
{
    private static readonly HashSet<string> SupportedAudioExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav" };

    private readonly IUserWorkspace _workspace;
    private readonly ILogger<CutterService> _logger;

    public CutterService(
        IUserWorkspace workspace,
        ILogger<CutterService>? logger = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _logger = logger ?? NullLogger<CutterService>.Instance;
    }

    public async Task<CutterPageState> LoadAsync(CancellationToken cancellationToken = default)
    {
        var currentFile = _workspace.AudioService.GetCurrentFile();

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
                if (!Directory.Exists(_workspace.RootPath))
                {
                    return [];
                }

                var files = await FileUtils.GetAllFilesContains(_workspace.RootPath, "Cutter")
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
            _logger.LogWarning(ex, "Could not load existing cut files from '{RootPath}'.", _workspace.RootPath);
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

        Directory.CreateDirectory(_workspace.RootPath);

        var cutter = new AudioFile();
        source.CopyTo(cutter);

        var modeLabel = normalized.Mode == AudioCutMode.RemoveSelection ? "Cut Out" : "Trimmed";
        cutter.Title = $"{source.Title} ({modeLabel})";
        cutter.Extension = normalized.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav";
        cutter.WWWRootPath = _workspace.RootPath;
        cutter.FileName = _workspace.ReserveUniqueFileName(
            AudioFileName.ForCut(source.Title, normalized),
            isPathInUse: null,
            cutter.Extension);

        try
        {
            await _workspace.RunJobAsync(AudioJobKind.Processing, async ct =>
            {
                // The cut never outlasts its source, so the source length bounds the output size.
                _workspace.EnsureCapacity(AudioSizeEstimator.EstimateBytes(
                    source.Duration,
                    normalized.OutputFormat,
                    normalized.Mp3Bitrate));

                await AudioProcessor.CutAsync(
                    source.FilePath,
                    cutter.FilePath,
                    normalized,
                    ct).ConfigureAwait(false);

                try
                {
                    _workspace.EnsureCapacity(0);
                }
                catch
                {
                    TryDeleteFile(cutter.FilePath);
                    throw;
                }

                cutter.Size = new FileInfo(cutter.FilePath).Length;
                cutter.Duration = await Task.Run(
                    () => AudioProcessor.GetDuration(cutter.FilePath),
                    ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);

            cutter.Created = true;
            cutter.IsChanged = true;

            _workspace.Touch();
            return cutter;
        }
        finally
        {
            _workspace.ReleaseReservedPaths(cutter.FilePath);
        }
    }

    public async Task<bool> DeleteCutAsync(AudioFile cut, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cut);

        if (string.IsNullOrWhiteSpace(cut.FilePath))
        {
            return false;
        }

        var fullTarget = Path.GetFullPath(cut.FilePath);
        if (!WorkspacePathGuard.IsWithinRoot(_workspace.RootPath, fullTarget))
        {
            _logger.LogWarning("Refused to delete file outside workspace audio root: '{FilePath}'.", fullTarget);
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

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not remove cut file '{FilePath}'.", path);
        }
    }

    private AudioFile CreateCutAudioFile(string path)
    {
        var file = AudioFile.Init(path, _workspace.RootPath);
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
}

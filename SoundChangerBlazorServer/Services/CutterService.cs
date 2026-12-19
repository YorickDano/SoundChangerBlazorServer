using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

public sealed record CutterWorkspaceState(
    AudioFile? CurrentFile,
    IReadOnlyList<AudioFile> SavedCuts,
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

    public async Task<CutterWorkspaceState> LoadAsync(CancellationToken cancellationToken = default)
    {
        var currentTrack = _workspace.AudioService.GetCurrentTrack();

        if (currentTrack is null || string.IsNullOrEmpty(currentTrack.FullPath) || !File.Exists(currentTrack.FullPath))
        {
            return new CutterWorkspaceState(
                null,
                [],
                "Open an audio file in Studio before using the cutter.");
        }

        var snapshot = await CreateSnapshotAsync(currentTrack, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return new CutterWorkspaceState(
                null,
                [],
                "Could not read the current audio file.");
        }

        try
        {
            var savedCuts = await LoadSavedCutsAsync(cancellationToken).ConfigureAwait(false);
            return new CutterWorkspaceState(snapshot, savedCuts, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load existing cut files from '{RootPath}'.", _workspace.RootPath);
            return new CutterWorkspaceState(
                snapshot,
                [],
                "Could not load the previously created cuts.");
        }
    }

    public async Task<AudioFile?> LoadSnapshotAsync(AudioFile source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (string.IsNullOrEmpty(source.FullPath) || !File.Exists(source.FullPath))
        {
            return null;
        }

        return await CreateSnapshotAsync(source, cancellationToken).ConfigureAwait(false);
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
            FadeInSeconds = Math.Round(settings.FadeInSeconds, 2),
            FadeOutSeconds = Math.Round(settings.FadeOutSeconds, 2),
            CrossfadeSeconds = settings.Mode == AudioCutMode.RemoveSelection
                ? Math.Round(settings.CrossfadeSeconds, 2)
                : 0,
            OutputFormat = settings.OutputFormat,
            Mp3BitrateKbps = settings.Mp3BitrateKbps
        };
        normalized.Normalize();

        Directory.CreateDirectory(_workspace.RootPath);

        var cutFile = source.Clone();
        var modeLabel = normalized.Mode == AudioCutMode.RemoveSelection ? "Cut Out" : "Trimmed";
        cutFile.Title = $"{source.Title} ({modeLabel})";
        cutFile.Extension = normalized.OutputFormat == AudioOutputFormat.Mp3 ? ".mp3" : ".wav";
        cutFile.DirectoryPath = _workspace.RootPath;
        cutFile.FileNameWithoutExtension = _workspace.ReserveUniqueFileName(
            AudioFileName.ForCut(source.Title, normalized),
            isPathInUse: null,
            cutFile.Extension);
        _workspace.ReservePaths(source.FullPath);

        try
        {
            var cachedSourceInfo = new AudioMediaInfo(source.Duration, source.SampleRateHz, source.Channels);
            var info = await MediaProbe.GetOrProbeAsync(
                source.FullPath,
                cachedSourceInfo,
                normalized.OutputFormat,
                cancellationToken).ConfigureAwait(false);

            var expectedDuration = EstimateCutDuration(info.Duration, normalized);
            var estimatedBytes = AudioSizeEstimator.EstimateBytes(
                expectedDuration,
                normalized.OutputFormat,
                normalized.Mp3BitrateKbps,
                sampleRateHz: info.SampleRateHz,
                channels: info.Channels);

            // Fail fast before waiting in queue, then re-verify inside the slot.
            AudioSizeEstimator.EnsureOutputSizeAllowed(estimatedBytes, normalized.OutputFormat);
            _workspace.EnsureSpaceAvailable(estimatedBytes);

            var maxInputDuration = source.IsProcessed
                ? TimeSpan.FromTicks(Math.Max(_workspace.Limits.MaxTrackDuration.Ticks, _workspace.Limits.MaxOutputDuration.Ticks))
                : _workspace.Limits.MaxTrackDuration;
            var cutOptions = new AudioProcessingOptions(
                MaxInputDuration: maxInputDuration,
                MaxOutputDuration: _workspace.Limits.MaxOutputDuration,
                MaxOutputBytes: _workspace.QuotaBytes,
                KnownSourceInfo: info);

            var cutInfo = await _workspace.RunJobAsync(AudioJobKind.Processing, async ct =>
            {
                _workspace.EnsureSpaceAvailable(estimatedBytes);

                var rendered = await AudioProcessor.CutAsync(
                    source.FullPath,
                    cutFile.FullPath,
                    normalized,
                    cutOptions,
                    cancellationToken: ct).ConfigureAwait(false);

                _workspace.VerifyWithinQuota();
                return rendered;
            }, cancellationToken).ConfigureAwait(false);

            cutFile.SizeBytes = new FileInfo(cutFile.FullPath).Length;
            cutFile.Duration = cutInfo.Duration;
            cutFile.SampleRateHz = cutInfo.SampleRateHz;
            cutFile.Channels = cutInfo.Channels;
            cutFile.IsProcessed = true;

            _workspace.MarkActive();
            _workspace.NotifyStorageChanged();
            return cutFile;
        }
        catch
        {
            StorageFileHelper.TryDeleteFile(cutFile.FullPath);
            throw;
        }
        finally
        {
            _workspace.ReleaseReservedPaths(source.FullPath, cutFile.FullPath);
        }
    }

    public async Task<bool> DeleteCutAsync(AudioFile cut, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cut);

        if (string.IsNullOrWhiteSpace(cut.FullPath))
        {
            return false;
        }

        var fullTarget = Path.GetFullPath(cut.FullPath);
        if (!WorkspacePathGuard.IsWithinRoot(_workspace.RootPath, fullTarget))
        {
            _logger.LogWarning(
                "Refused to delete file outside workspace audio root ({FileSummary}).",
                LogRedaction.Summarize(cut.FileName));
            return false;
        }

        // If this cut was also added to the Studio library (via "Studio" or "Cut again"),
        // remove it through IAudioService so library metadata stays in sync with disk.
        var matchingTrackIds = _workspace.AudioService
            .GetTracks()
            .Where(track => !string.IsNullOrWhiteSpace(track.FullPath)
                            && string.Equals(Path.GetFullPath(track.FullPath), fullTarget, StringComparison.OrdinalIgnoreCase))
            .Select(track => track.Id)
            .ToArray();

        var deletedFromLibrary = false;
        foreach (var trackId in matchingTrackIds)
        {
            try
            {
                _workspace.AudioService.DeleteTrack(trackId);
                deletedFromLibrary = true;
            }
            catch (KeyNotFoundException)
            {
            }
        }

        var deletedFromDisk = await Task.Run(() =>
        {
            if (!File.Exists(fullTarget))
            {
                return false;
            }

            File.Delete(fullTarget);
            return true;
        }, cancellationToken).ConfigureAwait(false);

        if (deletedFromDisk)
        {
            _workspace.NotifyStorageChanged();
        }

        return deletedFromLibrary || deletedFromDisk;
    }

    private async Task<List<AudioFile>> LoadSavedCutsAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_workspace.RootPath))
        {
            return [];
        }

        var entries = new DirectoryInfo(_workspace.RootPath)
            .EnumerateFiles()
            .Where(info => AudioFileName.IsGeneratedCutFileName(info.Name)
                           && SupportedAudioExtensions.Contains(info.Extension))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .ToList();

        var cuts = new List<AudioFile>(entries.Count);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            cuts.Add(await CreateCutAudioFileAsync(entry, cancellationToken).ConfigureAwait(false));
        }

        return cuts;
    }

    private async Task<AudioFile> CreateCutAudioFileAsync(FileInfo fileInfo, CancellationToken cancellationToken)
    {
        var file = AudioFile.FromFilePath(fileInfo.FullName, _workspace.RootPath);
        file.SizeBytes = fileInfo.Length;

        try
        {
            var info = await MediaProbe.ProbeAsync(fileInfo.FullName, cancellationToken)
                .ConfigureAwait(false);
            if (info is { Duration.Ticks: > 0 } resolved)
            {
                file.Duration = resolved.Duration;
                file.SampleRateHz = resolved.SampleRateHz;
                file.Channels = resolved.Channels;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read duration for cut file ({FileSummary}).", LogRedaction.Summarize(fileInfo.Name));
        }

        return file;
    }

    private static TimeSpan EstimateCutDuration(TimeSpan sourceDuration, AudioCutSettings settings)
    {
        var totalSeconds = Math.Max(0, sourceDuration.TotalSeconds);
        var start = Math.Clamp(settings.StartSeconds, 0, totalSeconds);
        var end = Math.Clamp(settings.EndSeconds, start, totalSeconds);
        var selection = Math.Max(0, end - start);

        var expectedSeconds = settings.Mode == AudioCutMode.RemoveSelection
            ? Math.Max(0, totalSeconds - selection)
            : selection;
        return TimeSpan.FromSeconds(expectedSeconds);
    }

    private async Task<AudioFile?> CreateSnapshotAsync(AudioFile source, CancellationToken cancellationToken)
    {
        // Work with a snapshot so probing duration never mutates shared library state.
        var snapshot = source.Clone();
        snapshot.Id = source.Id;

        if (snapshot.SizeBytes <= 0 && File.Exists(snapshot.FullPath))
        {
            snapshot.SizeBytes = new FileInfo(snapshot.FullPath).Length;
        }

        if (snapshot.Duration <= TimeSpan.Zero)
        {
            try
            {
                var info = await MediaProbe.ProbeOrThrowAsync(snapshot.FullPath, cancellationToken)
                    .ConfigureAwait(false);
                snapshot.Duration = info.Duration;
                snapshot.SampleRateHz = info.SampleRateHz;
                snapshot.Channels = info.Channels;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Could not read duration of audio file ({FileSummary}) for cutter.",
                    LogRedaction.Summarize(snapshot.FileName));
                return null;
            }
        }

        return snapshot;
    }
}

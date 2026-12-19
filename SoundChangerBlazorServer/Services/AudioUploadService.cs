using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Handles the browser-only file upload and conversion flow scoped to a single
/// user or guest workspace. All uploads stage into a reserved <c>.upload</c> file,
/// are inspected via <see cref="MediaProbe"/> before promotion or transcoding,
/// and the resulting <see cref="AudioFile"/> is registered by the page.
/// </summary>
public sealed class AudioUploadService
{
    private const string StagingExtension = ".upload";

    private readonly IUserWorkspace _workspace;
    private readonly ILogger<AudioUploadService> _logger;

    public AudioUploadService(
        IUserWorkspace workspace,
        ILogger<AudioUploadService>? logger = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _logger = logger ?? NullLogger<AudioUploadService>.Instance;
    }

    public async Task<AudioFile> SaveUploadAsync(IBrowserFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);

        // The browser-declared size is checked up front for a friendly error;
        // ReserveSpace prevents concurrent uploads from racing past the quota,
        // and OpenReadStream(maxAllowedSize) enforces the real byte count.
        var maxUploadBytes = _workspace.Limits.MaxUploadBytes;
        if (file.Size > maxUploadBytes)
        {
            throw AudioLimitExceededException.UploadTooLarge(maxUploadBytes);
        }

        var originalName = Path.GetFileName(file.Name);
        var title = Path.GetFileNameWithoutExtension(originalName);
        var uniqueBaseName = _workspace.ReserveUniqueFileName(
            AudioFileName.Sanitize(title),
            isPathInUse: null,
            StagingExtension,
            ".mp3",
            ".wav");

        var stagingPath = Path.Combine(_workspace.RootPath, uniqueBaseName + StagingExtension);
        var mp3Path = Path.Combine(_workspace.RootPath, uniqueBaseName + ".mp3");
        var wavPath = Path.Combine(_workspace.RootPath, uniqueBaseName + ".wav");

        var audioFile = new AudioFile
        {
            Title = title,
            FileNameWithoutExtension = uniqueBaseName,
            DirectoryPath = _workspace.RootPath,
            SizeBytes = file.Size
        };

        try
        {
            await WriteUploadedFileWithReservationAsync(file, stagingPath, maxUploadBytes, cancellationToken)
                .ConfigureAwait(false);

            var inspection = await MediaProbe.InspectUploadAsync(stagingPath, cancellationToken)
                .ConfigureAwait(false);
            if (inspection.MediaInfo.Duration > _workspace.Limits.MaxTrackDuration)
            {
                throw AudioLimitExceededException.TrackTooLong(
                    inspection.MediaInfo.Duration,
                    _workspace.Limits.MaxTrackDuration);
            }

            if (inspection.Disposition == MediaUploadDisposition.KeepAsMp3)
            {
                // Verify the actual packet stream duration under the processing job lane
                // so forged Xing/VBRI headers cannot smuggle decompression bombs or bypass
                // concurrency/timeout limits.
                await _workspace.RunJobAsync(AudioJobKind.Processing, async ct =>
                {
                    await MediaProbe.VerifyMp3DurationAsync(
                        stagingPath,
                        inspection.MediaInfo.Duration,
                        _workspace.Limits.MaxTrackDuration,
                        ct).ConfigureAwait(false);
                    return true;
                }, cancellationToken).ConfigureAwait(false);

                audioFile.Extension = ".mp3";
                File.Move(stagingPath, audioFile.FullPath);
                RecordValidatedFile(audioFile, inspection.MediaInfo);
            }
            else if (inspection.Disposition == MediaUploadDisposition.KeepAsWav)
            {
                audioFile.Extension = ".wav";
                File.Move(stagingPath, audioFile.FullPath);
                RecordValidatedFile(audioFile, inspection.MediaInfo);
            }
            else
            {
                audioFile.Extension = ".mp3";
                await TranscodeStagingToMp3Async(stagingPath, audioFile, inspection.MediaInfo, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CleanupOutputFiles(mp3Path, wavPath);
            throw;
        }
        catch (UserFacingException)
        {
            CleanupOutputFiles(mp3Path, wavPath);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process uploaded audio file ({FileSummary}).", LogRedaction.Summarize(originalName));
            CleanupOutputFiles(mp3Path, wavPath);
            throw;
        }
        finally
        {
            StorageFileHelper.TryDeleteFile(stagingPath);
            _workspace.ReleaseReservedPaths(stagingPath, mp3Path, wavPath);
        }

        _workspace.MarkActive();
        _workspace.NotifyStorageChanged();
        return audioFile;
    }

    private async Task TranscodeStagingToMp3Async(
        string stagingPath,
        AudioFile audioFile,
        AudioMediaInfo sourceInfo,
        CancellationToken cancellationToken)
    {
        var sourceBytes = new FileInfo(stagingPath).Length;
        var estimatedMp3Bytes = AudioSizeEstimator.EstimateBytes(sourceInfo.Duration, AudioOutputFormat.Mp3);
        var netAdditionalBytes = Math.Max(0, estimatedMp3Bytes - sourceBytes);
        _workspace.EnsureSpaceAvailable(netAdditionalBytes);

        // Cap transcoding just beyond the allowed >5% duration deviation (and MaxTrackDuration)
        // so forged container headers fail fast instead of burning full MaxTrackDuration CPU.
        var deviationCapSeconds = Math.Min(
            _workspace.Limits.MaxTrackDuration.TotalSeconds + 1.0,
            sourceInfo.Duration.TotalSeconds * (1.0 + MediaProbe.MaxDurationDeviationRatio)
            + MediaProbe.MinDurationToleranceSeconds + 0.5);
        var transcodeOptions = new AudioProcessingOptions(
            MaxOutputDuration: TimeSpan.FromSeconds(Math.Max(0.5, deviationCapSeconds)),
            MaxOutputBytes: _workspace.QuotaBytes,
            KnownSourceInfo: sourceInfo);

        await _workspace.RunJobAsync(AudioJobKind.Processing, async ct =>
        {
            _workspace.EnsureSpaceAvailable(netAdditionalBytes);
            await AudioProcessor.ConvertToMp3Async(
                stagingPath,
                audioFile.FullPath,
                AudioProcessor.DefaultMp3BitrateKbps,
                channels: null,
                transcodeOptions,
                cancellationToken: ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);

        // Drop the staging file first so the quota check counts only the stored MP3.
        StorageFileHelper.TryDeleteFile(stagingPath);
        await ValidateStoredFileAsync(audioFile, sourceInfo.Duration, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteUploadedFileWithReservationAsync(
        IBrowserFile file,
        string destinationPath,
        long maxUploadBytes,
        CancellationToken cancellationToken)
    {
        using var reservation = _workspace.ReserveSpace(file.Size);
        var maxAllowedBytes = Math.Min(maxUploadBytes, reservation.RemainingBytes);

        // Lazily create the workspace directory only after quota reservation succeeds.
        Directory.CreateDirectory(_workspace.RootPath);

        await using var uploadStream = file.OpenReadStream(maxAllowedSize: maxAllowedBytes);
        await using var fileStream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);

        await uploadStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Rejects stored files that push the workspace over its quota, cannot be probed,
    /// or exceed the maximum track duration; records metadata otherwise.
    /// </summary>
    private async Task ValidateStoredFileAsync(
        AudioFile audioFile,
        TimeSpan expectedDuration,
        CancellationToken cancellationToken)
    {
        var info = await MediaProbe.ProbeOrThrowAsync(audioFile.FullPath, cancellationToken)
            .ConfigureAwait(false);

        if (MediaProbe.IsDurationDeviationExceeded(info.Duration, expectedDuration))
        {
            throw UserFacingException.UnreadableAudio();
        }

        RecordValidatedFile(audioFile, info);
    }

    private void RecordValidatedFile(AudioFile audioFile, AudioMediaInfo info)
    {
        audioFile.SizeBytes = new FileInfo(audioFile.FullPath).Length;
        _workspace.VerifyWithinQuota();

        if (info.Duration > _workspace.Limits.MaxTrackDuration)
        {
            throw AudioLimitExceededException.TrackTooLong(info.Duration, _workspace.Limits.MaxTrackDuration);
        }

        audioFile.Duration = info.Duration;
        audioFile.SampleRateHz = info.SampleRateHz;
        audioFile.Channels = info.Channels;
    }

    private static void CleanupOutputFiles(string mp3Path, string wavPath)
    {
        StorageFileHelper.TryDeleteFile(mp3Path);
        StorageFileHelper.TryDeleteFile(wavPath);
    }
}

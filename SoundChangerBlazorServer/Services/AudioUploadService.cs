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
/// and the resulting <see cref="AudioFile"/> is registered in the workspace library
/// before path reservations are released.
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
        // ReserveWrite prevents concurrent uploads from racing past the quota,
        // and OpenReadStream(maxAllowedSize) enforces the real byte count.
        var maxUploadBytes = _workspace.Limits.MaxUploadBytes;
        if (file.Size > maxUploadBytes)
        {
            throw UserFacingException.UploadTooLarge(maxUploadBytes);
        }

        var originalName = Path.GetFileName(file.Name);
        var title = Path.GetFileNameWithoutExtension(originalName);
        var (uniqueBaseName, nameReservation) = _workspace.ReserveUniqueFileName(
            AudioFileName.Sanitize(title),
            StagingExtension,
            ".mp3",
            ".wav");

        var stagingPath = Path.Combine(_workspace.RootPath, uniqueBaseName + StagingExtension);
        var mp3Path = Path.Combine(_workspace.RootPath, uniqueBaseName + ".mp3");
        var wavPath = Path.Combine(_workspace.RootPath, uniqueBaseName + ".wav");

        var baseFile = new AudioFile
        {
            Title = title,
            FileNameWithoutExtension = uniqueBaseName,
            DirectoryPath = _workspace.RootPath,
            Kind = AudioFileKind.Original,
            SizeBytes = file.Size
        };

        using (nameReservation)
        {
            try
            {
                await WriteUploadedFileWithReservationAsync(file, stagingPath, maxUploadBytes, cancellationToken)
                    .ConfigureAwait(false);

                var inspection = await MediaProbe.InspectUploadAsync(stagingPath, cancellationToken)
                    .ConfigureAwait(false);
                if (inspection.MediaInfo.Duration > _workspace.Limits.MaxTrackDuration)
                {
                    throw UserFacingException.TrackTooLong(
                        inspection.MediaInfo.Duration,
                        _workspace.Limits.MaxTrackDuration);
                }

                AudioFile finalFile;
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

                    File.Move(stagingPath, mp3Path);
                    finalFile = BuildValidatedFile(baseFile with { Extension = ".mp3" }, inspection.MediaInfo);
                }
                else if (inspection.Disposition == MediaUploadDisposition.KeepAsWav)
                {
                    File.Move(stagingPath, wavPath);
                    finalFile = BuildValidatedFile(baseFile with { Extension = ".wav" }, inspection.MediaInfo);
                }
                else
                {
                    finalFile = await TranscodeStagingToMp3Async(
                        stagingPath,
                        baseFile with { Extension = ".mp3" },
                        inspection.MediaInfo,
                        cancellationToken).ConfigureAwait(false);
                }

                // Reference before release: add to library while nameReservation still protects the file.
                var registered = _workspace.AudioService.AddTrack(finalFile);
                _workspace.MarkActive();
                return registered;
            }
            catch (Exception ex) when (ex is UserFacingException || (ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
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
                if (StorageFileHelper.TryDeleteFile(stagingPath))
                {
                    _workspace.NotifyStorageChanged();
                }
            }
        }
    }

    private async Task<AudioFile> TranscodeStagingToMp3Async(
        string stagingPath,
        AudioFile targetFile,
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
            using var byteReservation = _workspace.ReserveWrite(netAdditionalBytes);
            await AudioProcessor.ConvertToMp3Async(
                stagingPath,
                targetFile.FullPath,
                AudioRanges.DefaultMp3BitrateKbps,
                channels: null,
                transcodeOptions,
                cancellationToken: ct).ConfigureAwait(false);

            // Drop the staging file and release upfront estimate before quota check.
            StorageFileHelper.TryDeleteFile(stagingPath);
            byteReservation.ReleaseBytes();
            _workspace.VerifyWithinQuota();
            return true;
        }, cancellationToken).ConfigureAwait(false);

        // Post-job probe uses CancellationToken.None so completed transcodes are not orphaned (CORE-13).
        return await ValidateStoredFileAsync(targetFile, sourceInfo.Duration, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task WriteUploadedFileWithReservationAsync(
        IBrowserFile file,
        string destinationPath,
        long maxUploadBytes,
        CancellationToken cancellationToken)
    {
        using var reservation = _workspace.ReserveWrite(file.Size);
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
    private async Task<AudioFile> ValidateStoredFileAsync(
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

        return BuildValidatedFile(audioFile, info);
    }

    private AudioFile BuildValidatedFile(AudioFile audioFile, AudioMediaInfo info)
    {
        var sizeBytes = new FileInfo(audioFile.FullPath).Length;
        _workspace.VerifyWithinQuota();

        if (info.Duration > _workspace.Limits.MaxTrackDuration)
        {
            throw UserFacingException.TrackTooLong(info.Duration, _workspace.Limits.MaxTrackDuration);
        }

        return audioFile with
        {
            SizeBytes = sizeBytes,
            Duration = info.Duration,
            SampleRateHz = info.SampleRateHz,
            Channels = info.Channels
        };
    }

    private void CleanupOutputFiles(string mp3Path, string wavPath)
    {
        var deletedMp3 = StorageFileHelper.TryDeleteFile(mp3Path);
        var deletedWav = StorageFileHelper.TryDeleteFile(wavPath);
        if (deletedMp3 || deletedWav)
        {
            _workspace.NotifyStorageChanged();
        }
    }
}

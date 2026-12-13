using System.Buffers;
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
/// user or guest workspace. The resulting <see cref="AudioFile"/> is registered
/// with the workspace's <see cref="SoundChanger.Core.Services.Interfaces.IAudioService"/> by the page.
/// </summary>
public sealed class AudioUploadService
{
    private static readonly HashSet<string> DirectlySupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".wav", ".mp3" };

    private static readonly SearchValues<char> InvalidFileNameChars =
        SearchValues.Create(Path.GetInvalidFileNameChars());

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
        var audioFile = new AudioFile
        {
            Title = Path.GetFileNameWithoutExtension(originalName),
            Extension = GetSafeExtension(originalName),
            DirectoryPath = _workspace.RootPath,
            SizeBytes = file.Size
        };

        if (DirectlySupportedExtensions.Contains(audioFile.Extension))
        {
            return await SaveDirectFileAsync(file, audioFile, maxUploadBytes, cancellationToken)
                .ConfigureAwait(false);
        }

        return await ConvertAndSaveAsMp3Async(file, audioFile, maxUploadBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<AudioFile> SaveDirectFileAsync(
        IBrowserFile file,
        AudioFile audioFile,
        long maxUploadBytes,
        CancellationToken cancellationToken)
    {
        audioFile.FileNameWithoutExtension = _workspace.ReserveUniqueFileName(
            AudioFileName.Sanitize(audioFile.Title),
            isPathInUse: null,
            audioFile.Extension);

        try
        {
            await WriteUploadedFileWithReservationAsync(file, audioFile.FullPath, maxUploadBytes, cancellationToken)
                .ConfigureAwait(false);

            await ValidateStoredFileAsync(audioFile, cancellationToken).ConfigureAwait(false);
            _workspace.MarkActive();
            _workspace.NotifyStorageChanged();
            return audioFile;
        }
        catch
        {
            StorageFileHelper.TryDeleteFile(audioFile.FullPath);
            throw;
        }
        finally
        {
            _workspace.ReleaseReservedPaths(audioFile.FullPath);
        }
    }

    private async Task<AudioFile> ConvertAndSaveAsMp3Async(
        IBrowserFile file,
        AudioFile audioFile,
        long maxUploadBytes,
        CancellationToken cancellationToken)
    {
        var sourceExtension = string.IsNullOrEmpty(audioFile.Extension) ? ".upload" : audioFile.Extension;
        var uniqueBaseName = _workspace.ReserveUniqueFileName(
            AudioFileName.Sanitize(audioFile.Title),
            isPathInUse: null,
            sourceExtension,
            ".mp3");
        var sourcePath = Path.Combine(_workspace.RootPath, uniqueBaseName + sourceExtension);

        audioFile.FileNameWithoutExtension = uniqueBaseName;
        audioFile.Extension = ".mp3";

        try
        {
            await WriteUploadedFileWithReservationAsync(file, sourcePath, maxUploadBytes, cancellationToken)
                .ConfigureAwait(false);

            // Probe duration and verify projected MP3 quota BEFORE queueing FFmpeg so
            // long or unreadable uploads never wait in line or burn CPU.
            var sourceInfo = await AudioMetadataProber.ProbeOrThrowAsync(sourcePath, cancellationToken)
                .ConfigureAwait(false);
            if (sourceInfo.Duration > _workspace.Limits.MaxTrackDuration)
            {
                throw AudioLimitExceededException.TrackTooLong(sourceInfo.Duration, _workspace.Limits.MaxTrackDuration);
            }

            var sourceBytes = new FileInfo(sourcePath).Length;
            var estimatedMp3Bytes = AudioSizeEstimator.EstimateBytes(sourceInfo.Duration, AudioOutputFormat.Mp3);
            var netAdditionalBytes = Math.Max(0, estimatedMp3Bytes - sourceBytes);
            _workspace.EnsureSpaceAvailable(netAdditionalBytes);

            await _workspace.RunJobAsync(AudioJobKind.Processing, async ct =>
            {
                _workspace.EnsureSpaceAvailable(netAdditionalBytes);
                await AudioProcessor.ConvertToMp3Async(
                    sourcePath,
                    audioFile.FullPath,
                    AudioProcessor.DefaultMp3BitrateKbps,
                    sourceInfo.Channels > 0 ? sourceInfo.Channels : null,
                    cancellationToken: ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);

            // Drop the original first so the quota check counts only the stored MP3.
            StorageFileHelper.TryDeleteFile(sourcePath);
            await ValidateStoredFileAsync(audioFile, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StorageFileHelper.TryDeleteFile(audioFile.FullPath);
            throw;
        }
        catch (UserFacingException)
        {
            StorageFileHelper.TryDeleteFile(audioFile.FullPath);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process uploaded audio file '{FileName}'.", Path.GetFileName(file.Name));
            StorageFileHelper.TryDeleteFile(audioFile.FullPath);
            throw;
        }
        finally
        {
            StorageFileHelper.TryDeleteFile(sourcePath);
            _workspace.ReleaseReservedPaths(sourcePath, audioFile.FullPath);
        }

        _workspace.MarkActive();
        _workspace.NotifyStorageChanged();
        return audioFile;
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
    private async Task ValidateStoredFileAsync(AudioFile audioFile, CancellationToken cancellationToken)
    {
        audioFile.SizeBytes = new FileInfo(audioFile.FullPath).Length;
        _workspace.VerifyWithinQuota();

        var info = await AudioMetadataProber.ProbeOrThrowAsync(audioFile.FullPath, cancellationToken)
            .ConfigureAwait(false);
        if (info.Duration > _workspace.Limits.MaxTrackDuration)
        {
            throw AudioLimitExceededException.TrackTooLong(info.Duration, _workspace.Limits.MaxTrackDuration);
        }

        audioFile.Duration = info.Duration;
        audioFile.SampleRateHz = info.SampleRateHz;
        audioFile.Channels = info.Channels;
    }

    private static string GetSafeExtension(string fileName)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();

        if (extension.Length is 0 or > 10
            || extension.AsSpan().ContainsAny(InvalidFileNameChars))
        {
            return string.Empty;
        }

        return extension;
    }
}

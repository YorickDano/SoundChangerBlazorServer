using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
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
    public const long MaxUploadBytes = 256L * 1024 * 1024;

    private static readonly HashSet<string> DirectlySupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".wav", ".mp3" };

    private readonly IUserWorkspace _workspace;
    private readonly ILogger<AudioUploadService> _logger;

    public AudioUploadService(
        IUserWorkspace workspace,
        ILogger<AudioUploadService>? logger = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _logger = logger ?? NullLogger<AudioUploadService>.Instance;
    }

    public Task<AudioFile> ReadAsync(InputFileChangeEventArgs e, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(e);

        return ReadAsync(e.File, cancellationToken);
    }

    public async Task<AudioFile> ReadAsync(IBrowserFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);

        Directory.CreateDirectory(_workspace.RootPath);

        var originalName = Path.GetFileName(file.Name);
        var title = Path.GetFileNameWithoutExtension(originalName);
        var extension = GetSafeExtension(originalName);

        var audioFile = new AudioFile
        {
            Title = title,
            Extension = extension,
            WWWRootPath = _workspace.RootPath,
            Size = file.Size,
            Created = true
        };

        if (DirectlySupportedExtensions.Contains(extension))
        {
            var uniqueName = _workspace.ReserveUniqueFileName(
                AudioFileName.Sanitize(title),
                isPathInUse: null,
                extension);
            audioFile.FileName = uniqueName;

            try
            {
                await SaveUploadedFileAsync(file, audioFile.FilePath, cancellationToken).ConfigureAwait(false);
                audioFile.Size = new FileInfo(audioFile.FilePath).Length;
                _workspace.Touch();
                return audioFile;
            }
            catch
            {
                TryDelete(audioFile.FilePath);
                throw;
            }
            finally
            {
                _workspace.ReleaseReservedPaths(audioFile.FilePath);
            }
        }

        var sourceExtension = string.IsNullOrEmpty(extension) ? ".upload" : extension;
        var uniqueBaseName = _workspace.ReserveUniqueFileName(
            AudioFileName.Sanitize(title),
            isPathInUse: null,
            sourceExtension,
            ".mp3");
        var sourcePath = Path.Combine(_workspace.RootPath, uniqueBaseName + sourceExtension);

        audioFile.FileName = uniqueBaseName;
        audioFile.Extension = ".mp3";

        try
        {
            await SaveUploadedFileAsync(file, sourcePath, cancellationToken).ConfigureAwait(false);
            await AudioProcessor.ConvertToMp3Async(
                sourcePath,
                audioFile.FilePath,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process uploaded audio file '{FileName}'.", originalName);
            TryDelete(audioFile.FilePath);
            throw;
        }
        finally
        {
            TryDelete(sourcePath);
            _workspace.ReleaseReservedPaths(sourcePath, audioFile.FilePath);
        }

        audioFile.Size = new FileInfo(audioFile.FilePath).Length;
        _workspace.Touch();
        return audioFile;
    }

    private static string GetSafeExtension(string fileName)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();

        if (extension.Length is 0 or > 10
            || extension.Any(c => Path.GetInvalidFileNameChars().Contains(c)))
        {
            return string.Empty;
        }

        return extension;
    }

    private static async Task SaveUploadedFileAsync(
        IBrowserFile file,
        string path,
        CancellationToken cancellationToken)
    {
        await using var uploadStream = file.OpenReadStream(maxAllowedSize: MaxUploadBytes);
        await using var fileStream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);

        await uploadStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Could not remove temporary upload file '{FilePath}'.", path);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogDebug(ex, "Permission denied while removing temporary upload file '{FilePath}'.", path);
        }
    }
}

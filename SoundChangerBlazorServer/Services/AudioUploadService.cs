using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Utils;

namespace SoundChangerBlazorServer.Services;

/// <summary>
/// Handles the browser-only file upload and conversion flow. The resulting
/// <see cref="AudioFile"/> is registered with the core audio library by the page.
/// </summary>
public sealed class AudioUploadService
{
    public const long MaxUploadBytes = 256L * 1024 * 1024;

    private static readonly HashSet<string> DirectlySupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".wav", ".mp3" };

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly AudioStorageOptions _storageOptions;
    private readonly ILogger<AudioUploadService> _logger;
    private readonly Lock _reservationLock = new();
    private readonly HashSet<string> _reservedPaths = new(PathComparer);

    public AudioUploadService(
        AudioStorageOptions storageOptions,
        ILogger<AudioUploadService>? logger = null)
    {
        _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(storageOptions));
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

        Directory.CreateDirectory(_storageOptions.RootPath);

        var originalName = Path.GetFileName(file.Name);
        var title = Path.GetFileNameWithoutExtension(originalName);
        var extension = GetSafeExtension(originalName);

        var audioFile = new AudioFile
        {
            Title = title,
            Extension = extension,
            WWWRootPath = _storageOptions.RootPath,
            Size = file.Size,
            Created = true
        };

        if (DirectlySupportedExtensions.Contains(extension))
        {
            var uniqueName = ReserveUniqueFileName(AudioFileName.Sanitize(title), extension);
            audioFile.FileName = uniqueName;

            try
            {
                await SaveUploadedFileAsync(file, audioFile.FilePath, cancellationToken).ConfigureAwait(false);
                audioFile.Size = new FileInfo(audioFile.FilePath).Length;
                return audioFile;
            }
            catch
            {
                TryDelete(audioFile.FilePath);
                throw;
            }
            finally
            {
                ReleaseReservedPaths(audioFile.FilePath);
            }
        }

        var sourceExtension = string.IsNullOrEmpty(extension) ? ".upload" : extension;
        var uniqueBaseName = ReserveUniqueFileName(
            AudioFileName.Sanitize(title),
            sourceExtension,
            ".mp3");
        var sourcePath = Path.Combine(_storageOptions.RootPath, uniqueBaseName + sourceExtension);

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
            ReleaseReservedPaths(sourcePath, audioFile.FilePath);
        }

        audioFile.Size = new FileInfo(audioFile.FilePath).Length;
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

    private string ReserveUniqueFileName(string name, params string[] extensions)
    {
        lock (_reservationLock)
        {
            var candidate = name;
            var suffix = 1;

            while (extensions.Any(extension =>
                   {
                       var path = Path.Combine(_storageOptions.RootPath, candidate + extension);
                       return File.Exists(path) || _reservedPaths.Contains(path);
                   }))
            {
                candidate = $"{name}_{++suffix}";
            }

            foreach (var extension in extensions)
            {
                _reservedPaths.Add(Path.Combine(_storageOptions.RootPath, candidate + extension));
            }

            return candidate;
        }
    }

    private void ReleaseReservedPaths(params string[] paths)
    {
        lock (_reservationLock)
        {
            foreach (var path in paths)
            {
                _reservedPaths.Remove(path);
            }
        }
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

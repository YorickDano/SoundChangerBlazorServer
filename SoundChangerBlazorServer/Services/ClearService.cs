using SoundChanger.Core.Options;
using SoundChangerBlazorServer.Services.Interfaces;

namespace SoundChangerBlazorServer.Services;

public sealed class ClearService : IClearService
{
    private readonly AudioStorageOptions _storageOptions;

    public ClearService(AudioStorageOptions storageOptions)
    {
        _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(storageOptions));
    }

    public async Task ClearFiles()
    {
        var directoryInfo = new DirectoryInfo(_storageOptions.RootPath);

        await Task.Run(() =>
        {
            foreach (var file in new[] { "*.wav", "*.mp3" }
                         .SelectMany(directoryInfo.EnumerateFiles))
            {
                try
                {
                    file.Delete();
                }
                catch (IOException)
                {
                    // A file locked by a previous process will be cleaned up next time.
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        });
    }
}

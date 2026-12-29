using SoundChanger.Core.Jobs;
using SoundChanger.Core.Models;

namespace SoundChanger.Core.Services.Interfaces;

public interface IYoutubeDownloader
{
    /// <summary>
    /// Downloads audio for <paramref name="videoId"/> strictly inside the existing
    /// <paramref name="outputDirectory"/>; caller owns the directory.
    /// </summary>
    Task<(YoutubeTrack Track, string FilePath)> DownloadAudioAsync(
        string videoId,
        string outputDirectory,
        CancellationToken cancellationToken = default,
        IProgress<AudioJobProgress>? progress = null);
}

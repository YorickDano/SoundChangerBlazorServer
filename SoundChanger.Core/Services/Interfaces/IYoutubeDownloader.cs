using SoundChanger.Core.Models.YoutubeModels;

namespace SoundChanger.Core.Services.Interfaces;

public interface IYoutubeDownloader
{
    Task<(YoutubeVideo Video, string Path)> Download(
        string videoId,
        string outputDirectory,
        CancellationToken cancellationToken = default);

    Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default);

    Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
        string query,
        CancellationToken cancellationToken = default);

    Task<YoutubePlaylist> GetPlaylistAsync(
        string query,
        CancellationToken cancellationToken = default);
}

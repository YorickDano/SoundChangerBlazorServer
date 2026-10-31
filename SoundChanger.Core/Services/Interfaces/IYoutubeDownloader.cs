using SoundChanger.Core.Models;
using SoundChanger.Core.Models.YoutubeModels;

namespace SoundChanger.Core.Services.Interfaces;

public interface IYoutubeDownloader
{
    Task<(YoutubeVideo Video, string Path)> Download(
        string videoId,
        CancellationToken cancellationToken = default);

    Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default);

    Task<IEnumerable<YoutubeVideo>> GetVideosAsync(string query);

    Task<YoutubePlaylist> GetPlaylistAsync(string query);
}

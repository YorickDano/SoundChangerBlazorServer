using SoundChanger.Core.Models.YoutubeModels;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Tests.TestHelpers;

internal sealed class NullYoutubeDownloader : IYoutubeDownloader
{
    public Task<(YoutubeVideo Video, string Path)> Download(
        string videoId,
        string outputDirectory,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((new YoutubeVideo(), string.Empty));

    public Task<YoutubeVideo> GetVideo(string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(new YoutubeVideo { Id = id });

    public Task<IEnumerable<YoutubeVideo>> GetVideosAsync(
        string query,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IEnumerable<YoutubeVideo>>([]);

    public Task<YoutubePlaylist> GetPlaylistAsync(
        string query,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new YoutubePlaylist());
}

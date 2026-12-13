using SoundChanger.Core.Models;

namespace SoundChanger.Core.Services.Interfaces;

public interface IYoutubeTracksStore
{
    Task<CachedYoutubeTracks> LoadAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task SaveAsync(
        string userId,
        CachedYoutubeTracks tracks,
        CancellationToken cancellationToken = default);

    Task ClearAsync(
        string userId,
        CancellationToken cancellationToken = default);
}

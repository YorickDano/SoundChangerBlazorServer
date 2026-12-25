namespace SoundChanger.Infrastructure.YouTube;

public interface IYoutubeTracksStore
{
    Task<CachedYoutubeTracks> LoadAsync(
        string userId,
        CancellationToken cancellationToken = default);

    /// <exception cref="SoundChanger.Infrastructure.OAuth.YoutubeReauthorizationRequiredException">The user disconnected before the save.</exception>
    Task SaveAsync(
        string userId,
        CachedYoutubeTracks tracks,
        CancellationToken cancellationToken = default);

    Task ClearAsync(
        string userId,
        CancellationToken cancellationToken = default);
}

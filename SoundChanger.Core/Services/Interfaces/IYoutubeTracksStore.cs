using SoundChanger.Core.Models;

namespace SoundChanger.Core.Services.Interfaces;

public interface IYoutubeTracksStore
{
    Task<SavedYoutubeTracks> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(SavedYoutubeTracks tracks, CancellationToken cancellationToken = default);
}

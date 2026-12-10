using SoundChanger.Core.Models;

namespace SoundChanger.Core.Services.Interfaces;

public interface IUserStore
{
    Task UpsertAsync(
        string userId,
        string? email,
        string? displayName,
        string? avatarUrl,
        CancellationToken cancellationToken = default);

    Task<UserProfile?> GetAsync(string userId, CancellationToken cancellationToken = default);
}

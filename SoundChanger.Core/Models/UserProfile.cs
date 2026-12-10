namespace SoundChanger.Core.Models;

public sealed record UserProfile(
    string UserId,
    string? Email,
    string? DisplayName,
    string? AvatarUrl,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastSeenAtUtc);

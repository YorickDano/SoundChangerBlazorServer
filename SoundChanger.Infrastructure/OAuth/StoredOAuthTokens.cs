namespace SoundChanger.Infrastructure.OAuth;

public sealed record StoredOAuthTokens(
    string? AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAtUtc);

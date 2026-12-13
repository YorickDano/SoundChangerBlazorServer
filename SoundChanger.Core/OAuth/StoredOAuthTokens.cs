namespace SoundChanger.Core.OAuth;

public sealed record StoredOAuthTokens(
    string? AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAtUtc);

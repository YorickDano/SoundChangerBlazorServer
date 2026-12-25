namespace SoundChanger.Infrastructure.OAuth;

public sealed record StoredOAuthTokens(
    string? AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAtUtc)
{
    public override string ToString() =>
        $"StoredOAuthTokens {{ ExpiresAtUtc = {ExpiresAtUtc:O}, HasAccessToken = {AccessToken is not null}, HasRefreshToken = {RefreshToken is not null} }}";
}

using System.Text.Json.Serialization;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class GoogleTokenResponse
{
    public const int DefaultExpiresInSeconds = 3600;

    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresInSeconds { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("scope")]
    public string? Scope { get; set; }

    [JsonPropertyName("token_type")]
    public string? TokenType { get; set; }

    public string GetValidatedAccessToken()
    {
        if (string.IsNullOrWhiteSpace(AccessToken))
        {
            throw new GoogleOAuthException("Google did not return an access token.");
        }

        return AccessToken;
    }

    public DateTimeOffset GetExpiresAtUtc(DateTimeOffset nowUtc)
    {
        var lifetimeSeconds = ExpiresInSeconds > 0
            ? ExpiresInSeconds
            : DefaultExpiresInSeconds;
        return nowUtc.AddSeconds(lifetimeSeconds);
    }
}

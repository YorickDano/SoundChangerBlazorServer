namespace SoundChanger.Infrastructure.Options;

public sealed class GoogleOAuthOptions
{
    public const string SectionName = "Google";

    public const string DefaultScope = "https://www.googleapis.com/auth/youtube.readonly";
    public const string DefaultAuthUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string DefaultTokenUrl = "https://oauth2.googleapis.com/token";
    public const string DefaultRevokeUrl = "https://oauth2.googleapis.com/revoke";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Scope { get; set; } = DefaultScope;
    public string RedirectUri { get; set; } = string.Empty;
    public string TokenUrl { get; set; } = DefaultTokenUrl;
    public string AuthUrl { get; set; } = DefaultAuthUrl;
    public string? RevokeUrl { get; set; } = DefaultRevokeUrl;

    public bool IsSignInConfigured =>
        !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret);

    public static string RequireSetting(string? value, string settingName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"Google OAuth setting '{SectionName}:{settingName}' is not configured.");
        }

        return value;
    }
}

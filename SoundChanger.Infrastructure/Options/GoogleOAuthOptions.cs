namespace SoundChanger.Infrastructure.Options;

public sealed class GoogleOAuthOptions
{
    public const string SectionName = "Google";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string? AuthUrl { get; set; }
    public string? TokenUrl { get; set; }
    public string? UserInfoUrl { get; set; }
    public string? RevokeUrl { get; set; }

    public bool IsSignInConfigured =>
        !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret);
}

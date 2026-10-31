using SoundChanger.Core.Options;

namespace SoundChanger.Core.OAuth;

/// <summary>
/// Builds the Google authorization URL. This is separated from the Blazor
/// redirect logic so it can be unit tested without a browser.
/// </summary>
public sealed class GoogleAuthorizationUrlBuilder
{
    private readonly GoogleOAuthSettings _settings;

    public GoogleAuthorizationUrlBuilder(GoogleOAuthSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public string Build(string state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(state);

        var authUrl = Require(_settings.AuthUrl, nameof(GoogleOAuthSettings.AuthUrl));
        var clientId = Require(_settings.ClientId, nameof(GoogleOAuthSettings.ClientId));
        var redirectUri = Require(_settings.RedirectUri, nameof(GoogleOAuthSettings.RedirectUri));
        var scope = Require(_settings.Scope, nameof(GoogleOAuthSettings.Scope));

        var parameters = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = scope,
            ["response_type"] = "code",
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["include_granted_scopes"] = "true",
            ["state"] = state
        };

        var queryString = string.Join("&", parameters
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));

        var baseUrl = authUrl.TrimEnd('?', '&');
        var separator = baseUrl.Contains('?') ? '&' : '?';

        return $"{baseUrl}{separator}{queryString}";
    }

    private static string Require(string value, string settingName) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"Google:{settingName} is not configured.")
            : value;
}

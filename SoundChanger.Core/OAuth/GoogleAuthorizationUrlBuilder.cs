using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using SoundChanger.Core.Options;

namespace SoundChanger.Core.OAuth;

/// <summary>
/// Builds the Google authorization URL with PKCE S256 support. Separated from
/// HTTP endpoint redirects so it can be unit tested directly.
/// </summary>
public sealed class GoogleAuthorizationUrlBuilder
{
    private readonly GoogleOAuthSettings _settings;

    public GoogleAuthorizationUrlBuilder(GoogleOAuthSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public static string ComputePkceCodeChallenge(string codeVerifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64Url.EncodeToString(hash);
    }

    public string Build(
        string state,
        string codeChallenge,
        string? loginHint = null,
        string? prompt = "consent")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeChallenge);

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
            ["include_granted_scopes"] = "true",
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256"
        };

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            parameters["prompt"] = prompt;
        }

        if (!string.IsNullOrWhiteSpace(loginHint))
        {
            parameters["login_hint"] = loginHint;
        }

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

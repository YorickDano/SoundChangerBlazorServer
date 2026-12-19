using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using SoundChanger.Infrastructure.Options;

namespace SoundChanger.Infrastructure.OAuth;

/// <summary>
/// Builds the Google authorization URL with PKCE S256 support. Separated from
/// HTTP endpoint redirects so it can be unit tested directly.
/// </summary>
public sealed class GoogleAuthorizationUrlBuilder
{
    private readonly GoogleOAuthOptions _options;

    public GoogleAuthorizationUrlBuilder(GoogleOAuthOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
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
        string? prompt = "consent",
        string? redirectUri = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeChallenge);

        var authUrl = GoogleOAuthOptions.RequireSetting(_options.AuthUrl, nameof(GoogleOAuthOptions.AuthUrl));
        var clientId = GoogleOAuthOptions.RequireSetting(_options.ClientId, nameof(GoogleOAuthOptions.ClientId));
        var effectiveRedirectUri = GoogleOAuthOptions.RequireSetting(
            string.IsNullOrWhiteSpace(redirectUri) ? _options.RedirectUri : redirectUri,
            nameof(GoogleOAuthOptions.RedirectUri));
        var scope = GoogleOAuthOptions.RequireSetting(_options.Scope, nameof(GoogleOAuthOptions.Scope));

        var parameters = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = effectiveRedirectUri,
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
}

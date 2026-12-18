using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class GoogleOAuthClient : IGoogleOAuthClient
{
    public const string HttpClientName = "GoogleOAuth";
    public const string DefaultRevokeUrl = "https://oauth2.googleapis.com/revoke";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly GoogleOAuthOptions _options;

    public GoogleOAuthClient(
        IHttpClientFactory httpClientFactory,
        IOptions<GoogleOAuthOptions> options)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public Task<GoogleTokenResponse> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        CancellationToken cancellationToken = default) =>
        ExchangeCodeAsync(code, codeVerifier, redirectUri: null, cancellationToken);

    public Task<GoogleTokenResponse> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        string? redirectUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);

        var effectiveRedirectUri = GoogleOAuthOptions.RequireSetting(
            string.IsNullOrWhiteSpace(redirectUri) ? _options.RedirectUri : redirectUri,
            nameof(GoogleOAuthOptions.RedirectUri));

        return RequestTokenAsync(new Dictionary<string, string>
        {
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["client_id"] = GoogleOAuthOptions.RequireSetting(_options.ClientId, nameof(GoogleOAuthOptions.ClientId)),
            ["client_secret"] = GoogleOAuthOptions.RequireSetting(_options.ClientSecret, nameof(GoogleOAuthOptions.ClientSecret)),
            ["redirect_uri"] = effectiveRedirectUri,
            ["grant_type"] = "authorization_code"
        }, cancellationToken);
    }

    public Task<GoogleTokenResponse> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);

        return RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = GoogleOAuthOptions.RequireSetting(_options.ClientId, nameof(GoogleOAuthOptions.ClientId)),
            ["client_secret"] = GoogleOAuthOptions.RequireSetting(_options.ClientSecret, nameof(GoogleOAuthOptions.ClientSecret)),
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token"
        }, cancellationToken);
    }

    public async Task RevokeAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        var revokeUrl = string.IsNullOrWhiteSpace(_options.RevokeUrl)
            ? DefaultRevokeUrl
            : _options.RevokeUrl;

        using var client = _httpClientFactory.CreateClient(HttpClientName);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token
        });
        using var response = await client.PostAsync(revokeUrl, content, cancellationToken)
                                         .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var (error, description) = ParseOAuthError(body);
            throw new GoogleOAuthException(
                BuildErrorMessage("token revocation", response.StatusCode, error, description),
                error);
        }
    }

    private async Task<GoogleTokenResponse> RequestTokenAsync(
        IReadOnlyDictionary<string, string> form,
        CancellationToken cancellationToken)
    {
        var tokenUrl = GoogleOAuthOptions.RequireSetting(_options.TokenUrl, nameof(GoogleOAuthOptions.TokenUrl));

        using var client = _httpClientFactory.CreateClient(HttpClientName);
        using var content = new FormUrlEncodedContent(form);
        using var response = await client.PostAsync(tokenUrl, content, cancellationToken)
                                         .ConfigureAwait(false);

        var body = await response.Content.ReadAsStringAsync(cancellationToken)
                                     .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var (error, description) = ParseOAuthError(body);
            throw new GoogleOAuthException(
                BuildErrorMessage("token request", response.StatusCode, error, description),
                error);
        }

        GoogleTokenResponse? token;
        try
        {
            token = JsonSerializer.Deserialize<GoogleTokenResponse>(body);
        }
        catch (JsonException ex)
        {
            throw new GoogleOAuthException("Google returned a malformed token response.", innerException: ex);
        }

        if (token is null)
        {
            throw new GoogleOAuthException("Google returned an empty token response.");
        }

        if (string.IsNullOrWhiteSpace(token.AccessToken))
        {
            throw new GoogleOAuthException("Google did not return an access token.");
        }

        return token;
    }

    private static string BuildErrorMessage(
        string operation,
        HttpStatusCode statusCode,
        string? error,
        string? description)
    {
        var message = $"Google {operation} failed ({(int)statusCode})";

        if (!string.IsNullOrWhiteSpace(error))
        {
            message += $": {error}";
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            message += $" - {description}";
        }

        if (string.Equals(error, "invalid_client", StringComparison.OrdinalIgnoreCase))
        {
            message += ". Check that Google:ClientId and Google:ClientSecret belong to the same OAuth 2.0 client and that the secret has not been rotated";
        }

        return message + ".";
    }

    private static (string? Error, string? Description) ParseOAuthError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var error = root.TryGetProperty("error", out var errorElement)
                        && errorElement.ValueKind == JsonValueKind.String
                ? errorElement.GetString()
                : null;
            var description = root.TryGetProperty("error_description", out var descriptionElement)
                              && descriptionElement.ValueKind == JsonValueKind.String
                ? descriptionElement.GetString()
                : null;

            return (error, description);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class GoogleTokenService : IGoogleTokenService
{
    public const string HttpClientName = "GoogleOAuth";
    public const string DefaultRevokeUrl = "https://oauth2.googleapis.com/revoke";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly GoogleOAuthSettings _settings;

    public GoogleTokenService(
        IHttpClientFactory httpClientFactory,
        IOptions<GoogleOAuthSettings> settings)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _settings = settings?.Value ?? throw new ArgumentNullException(nameof(settings));
    }

    public Task<GoogleTokenResponse> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);

        return RequestTokenAsync(new Dictionary<string, string>
        {
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["client_id"] = Require(_settings.ClientId, nameof(GoogleOAuthSettings.ClientId)),
            ["client_secret"] = Require(_settings.ClientSecret, nameof(GoogleOAuthSettings.ClientSecret)),
            ["redirect_uri"] = Require(_settings.RedirectUri, nameof(GoogleOAuthSettings.RedirectUri)),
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
            ["client_id"] = Require(_settings.ClientId, nameof(GoogleOAuthSettings.ClientId)),
            ["client_secret"] = Require(_settings.ClientSecret, nameof(GoogleOAuthSettings.ClientSecret)),
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token"
        }, cancellationToken);
    }

    public async Task RevokeAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        using var client = _httpClientFactory.CreateClient(HttpClientName);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token
        });
        using var response = await client.PostAsync(DefaultRevokeUrl, content, cancellationToken)
                                         .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(BuildErrorMessage(response.StatusCode, body));
        }
    }

    private async Task<GoogleTokenResponse> RequestTokenAsync(
        Dictionary<string, string> form,
        CancellationToken cancellationToken)
    {
        var tokenUrl = Require(_settings.TokenUrl, nameof(GoogleOAuthSettings.TokenUrl));

        using var client = _httpClientFactory.CreateClient(HttpClientName);
        using var content = new FormUrlEncodedContent(form);
        using var response = await client.PostAsync(tokenUrl, content, cancellationToken)
                                         .ConfigureAwait(false);

        var body = await response.Content.ReadAsStringAsync(cancellationToken)
                                     .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(BuildErrorMessage(response.StatusCode, body));
        }

        GoogleTokenResponse? token;
        try
        {
            token = JsonSerializer.Deserialize<GoogleTokenResponse>(body);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Google returned a malformed token response.", ex);
        }

        if (token is null)
        {
            throw new InvalidOperationException("Google returned an empty token response.");
        }

        if (string.IsNullOrWhiteSpace(token.AccessToken))
        {
            throw new InvalidOperationException("Google did not return an access token.");
        }

        return token;
    }

    private static string BuildErrorMessage(HttpStatusCode statusCode, string body)
    {
        var (error, description) = ReadError(body);

        var message = $"Google token request failed ({(int)statusCode})";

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

    private static (string? Error, string? Description) ReadError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            var error = root.TryGetProperty("error", out var errorElement)
                ? errorElement.GetString()
                : null;
            var description = root.TryGetProperty("error_description", out var descriptionElement)
                ? descriptionElement.GetString()
                : null;

            return (error, description);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string Require(string value, string settingName) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"Google:{settingName} is not configured.")
            : value;
}

using Microsoft.Extensions.Options;
using SoundChanger.Core.Models;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;
using System.Text.Json;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class GoogleTokenService : IGoogleTokenService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly GoogleOAuthSettings _settings;

    public GoogleTokenService(IHttpClientFactory httpClientFactory,
                              IOptions<GoogleOAuthSettings> settings)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _settings = settings?.Value ?? throw new ArgumentNullException(nameof(settings));
    }

    public Task<GoogleTokenResponse> ExchangeCodeAsync(
        string code,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);

        return RequestTokenAsync(new Dictionary<string, string>
        {
            ["code"] = code,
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

    private async Task<GoogleTokenResponse> RequestTokenAsync(
        Dictionary<string, string> form,
        CancellationToken cancellationToken)
    {
        var tokenUrl = Require(_settings.TokenUrl, nameof(GoogleOAuthSettings.TokenUrl));

        using var client = _httpClientFactory.CreateClient();
        using var response = await client.PostAsync(
            tokenUrl,
            new FormUrlEncodedContent(form),
            cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Google token request failed ({(int)response.StatusCode}).");
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken)
                                     .ConfigureAwait(false);

        var token = JsonSerializer.Deserialize<GoogleTokenResponse>(body)
                    ?? throw new InvalidOperationException("Google returned an empty token response.");

        if (string.IsNullOrWhiteSpace(token.AccessToken))
        {
            throw new InvalidOperationException("Google did not return an access token.");
        }

        return token;
    }

    private static string Require(string value, string settingName) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"Google:{settingName} is not configured.")
            : value;
}

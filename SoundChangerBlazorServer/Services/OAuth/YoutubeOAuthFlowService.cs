using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChangerBlazorServer.Services.OAuth;

public sealed record YoutubeOAuthChallenge(
    string AuthorizationUrl,
    string ProtectedTicket,
    TimeSpan TicketLifetime);

public sealed record YoutubeOAuthCallbackRequest(
    string? CurrentUserId,
    string? ProtectedCookie,
    string? Code,
    string? State,
    string? Error,
    string? RedirectUri = null);

public sealed class YoutubeOAuthFlowService
{
    private readonly GoogleOAuthOptions _googleOptions;
    private readonly GoogleAuthorizationUrlBuilder _urlBuilder;
    private readonly IOAuthFlowProtector _flowProtector;
    private readonly IGoogleOAuthClient _oauthClient;
    private readonly IOAuthTokenStore _tokenStore;
    private readonly IYoutubeTracksStore _tracksStore;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<YoutubeOAuthFlowService> _logger;

    public YoutubeOAuthFlowService(
        IOptions<GoogleOAuthOptions> googleOptions,
        IOAuthFlowProtector flowProtector,
        IGoogleOAuthClient oauthClient,
        IOAuthTokenStore tokenStore,
        IYoutubeTracksStore tracksStore,
        TimeProvider? timeProvider = null,
        ILogger<YoutubeOAuthFlowService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(googleOptions);
        _googleOptions = googleOptions.Value;
        _urlBuilder = new GoogleAuthorizationUrlBuilder(_googleOptions);
        _flowProtector = flowProtector ?? throw new ArgumentNullException(nameof(flowProtector));
        _oauthClient = oauthClient ?? throw new ArgumentNullException(nameof(oauthClient));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _tracksStore = tracksStore ?? throw new ArgumentNullException(nameof(tracksStore));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<YoutubeOAuthFlowService>.Instance;
    }

    public Task<YoutubeOAuthChallenge> CreateConnectChallengeAsync(
        string userId,
        string? userEmail,
        CancellationToken cancellationToken = default) =>
        CreateConnectChallengeAsync(userId, userEmail, redirectUri: null, cancellationToken);

    public async Task<YoutubeOAuthChallenge> CreateConnectChallengeAsync(
        string userId,
        string? userEmail,
        string? redirectUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var state = CreateRandomToken();
        var codeVerifier = CreateRandomToken();
        var codeChallenge = GoogleAuthorizationUrlBuilder.ComputePkceCodeChallenge(codeVerifier);

        var existingTokens = await _tokenStore
            .GetTokensAsync(userId, cancellationToken)
            .ConfigureAwait(false);
        var prompt = string.IsNullOrWhiteSpace(existingTokens?.RefreshToken) ? "consent" : null;

        var effectiveRedirectUri = !string.IsNullOrWhiteSpace(_googleOptions.RedirectUri)
            ? _googleOptions.RedirectUri
            : redirectUri;

        var lifetime = _flowProtector.DefaultLifetime;
        var ticket = new OAuthFlowTicket(
            state,
            codeVerifier,
            userId,
            _timeProvider.GetUtcNow().Add(lifetime),
            effectiveRedirectUri);

        var protectedTicket = _flowProtector.Protect(ticket);
        var url = _urlBuilder.Build(
            state,
            codeChallenge,
            loginHint: userEmail,
            prompt: prompt,
            redirectUri: effectiveRedirectUri);

        return new YoutubeOAuthChallenge(url, protectedTicket, lifetime);
    }

    public async Task<string> HandleCallbackAsync(
        YoutubeOAuthCallbackRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.CurrentUserId))
        {
            return OAuthCallbackFeedback.BuildRedirect(
                OAuthCallbackFeedback.StatusFailed,
                OAuthCallbackFeedback.ReasonSignIn);
        }

        if (!_flowProtector.TryUnprotect(request.ProtectedCookie, out var ticket))
        {
            return OAuthCallbackFeedback.BuildRedirect(
                OAuthCallbackFeedback.StatusFailed,
                OAuthCallbackFeedback.ReasonState);
        }

        if (string.IsNullOrEmpty(request.State)
            || !FixedTimeStringEquals(ticket.State, request.State)
            || !string.Equals(ticket.UserId, request.CurrentUserId, StringComparison.Ordinal))
        {
            return OAuthCallbackFeedback.BuildRedirect(
                OAuthCallbackFeedback.StatusFailed,
                OAuthCallbackFeedback.ReasonState);
        }

        if (!string.IsNullOrWhiteSpace(request.Error))
        {
            return OAuthCallbackFeedback.BuildRedirect(
                OAuthCallbackFeedback.StatusFailed,
                OAuthCallbackFeedback.ReasonDenied);
        }

        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return OAuthCallbackFeedback.BuildRedirect(
                OAuthCallbackFeedback.StatusFailed,
                OAuthCallbackFeedback.ReasonExchange);
        }

        try
        {
            var effectiveRedirectUri = !string.IsNullOrWhiteSpace(ticket.RedirectUri)
                ? ticket.RedirectUri
                : !string.IsNullOrWhiteSpace(_googleOptions.RedirectUri)
                    ? _googleOptions.RedirectUri
                    : request.RedirectUri;

            var token = await _oauthClient
                .ExchangeCodeAsync(request.Code, ticket.CodeVerifier, effectiveRedirectUri, cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(token.AccessToken))
            {
                return OAuthCallbackFeedback.BuildRedirect(
                    OAuthCallbackFeedback.StatusFailed,
                    OAuthCallbackFeedback.ReasonExchange);
            }

            var lifetimeSeconds = token.ExpiresInSeconds > 0
                ? token.ExpiresInSeconds
                : GoogleTokenResponse.DefaultExpiresInSeconds;
            var expiresAtUtc = _timeProvider.GetUtcNow().AddSeconds(lifetimeSeconds);

            await _tokenStore.StoreTokensAsync(
                request.CurrentUserId,
                token.AccessToken,
                token.RefreshToken,
                expiresAtUtc,
                token.Scope,
                cancellationToken).ConfigureAwait(false);

            return OAuthCallbackFeedback.BuildRedirect(OAuthCallbackFeedback.StatusOk);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "YouTube OAuth token exchange failed for user '{UserId}'.", request.CurrentUserId);
            return OAuthCallbackFeedback.BuildRedirect(
                OAuthCallbackFeedback.StatusFailed,
                OAuthCallbackFeedback.ReasonExchange);
        }
    }

    public async Task DisconnectAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var tokens = await _tokenStore
            .GetTokensAsync(userId, cancellationToken)
            .ConfigureAwait(false);

        var tokenToRevoke = !string.IsNullOrWhiteSpace(tokens?.RefreshToken)
            ? tokens.RefreshToken
            : tokens?.AccessToken;

        if (!string.IsNullOrWhiteSpace(tokenToRevoke))
        {
            try
            {
                await _oauthClient.RevokeAsync(tokenToRevoke, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Could not revoke Google OAuth token upstream for user '{UserId}'; proceeding with local cleanup.",
                    userId);
            }
        }

        await _tokenStore.ClearTokensAsync(userId, cancellationToken).ConfigureAwait(false);
        await _tracksStore.ClearAsync(userId, cancellationToken).ConfigureAwait(false);
    }

    private static string CreateRandomToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url.EncodeToString(bytes);
    }

    private static bool FixedTimeStringEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}

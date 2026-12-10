using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChangerBlazorServer.Endpoints;

public sealed record OAuthConnectResult(
    string AuthorizationUrl,
    string ProtectedTicket,
    TimeSpan TicketLifetime);

public sealed record OAuthCallbackRequest(
    string? CurrentUserId,
    string? ProtectedCookie,
    string? Code,
    string? State,
    string? Error);

public sealed class OAuthCallbackHandler
{
    private readonly GoogleAuthorizationUrlBuilder _urlBuilder;
    private readonly IOAuthFlowProtector _flowProtector;
    private readonly IGoogleTokenService _googleTokenService;
    private readonly ITokenStorageService _tokenStorage;
    private readonly IYoutubeTracksStore _tracksStore;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OAuthCallbackHandler> _logger;

    public OAuthCallbackHandler(
        IOptions<GoogleOAuthSettings> googleSettings,
        IOAuthFlowProtector flowProtector,
        IGoogleTokenService googleTokenService,
        ITokenStorageService tokenStorage,
        IYoutubeTracksStore tracksStore,
        TimeProvider? timeProvider = null,
        ILogger<OAuthCallbackHandler>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(googleSettings);
        _urlBuilder = new GoogleAuthorizationUrlBuilder(googleSettings.Value);
        _flowProtector = flowProtector ?? throw new ArgumentNullException(nameof(flowProtector));
        _googleTokenService = googleTokenService ?? throw new ArgumentNullException(nameof(googleTokenService));
        _tokenStorage = tokenStorage ?? throw new ArgumentNullException(nameof(tokenStorage));
        _tracksStore = tracksStore ?? throw new ArgumentNullException(nameof(tracksStore));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<OAuthCallbackHandler>.Instance;
    }

    public async Task<OAuthConnectResult> CreateConnectChallengeAsync(
        string userId,
        string? userEmail,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var state = CreateRandomToken();
        var codeVerifier = CreateRandomToken();
        var codeChallenge = GoogleAuthorizationUrlBuilder.ComputePkceCodeChallenge(codeVerifier);

        var (_, existingRefreshToken, _) = await _tokenStorage
            .GetTokensAsync(userId, cancellationToken)
            .ConfigureAwait(false);
        var prompt = string.IsNullOrWhiteSpace(existingRefreshToken) ? "consent" : null;

        var lifetime = _flowProtector.DefaultLifetime;
        var ticket = new OAuthFlowTicket(
            state,
            codeVerifier,
            userId,
            _timeProvider.GetUtcNow().Add(lifetime));

        var protectedTicket = _flowProtector.Protect(ticket);
        var url = _urlBuilder.Build(state, codeChallenge, loginHint: userEmail, prompt: prompt);

        return new OAuthConnectResult(url, protectedTicket, lifetime);
    }

    public async Task<string> HandleCallbackAsync(
        OAuthCallbackRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.CurrentUserId))
        {
            return OAuthCallbackFeedback.BuildRedirect(
                OAuthCallbackFeedback.StatusFailed,
                OAuthCallbackFeedback.ReasonSignIn);
        }

        if (!_flowProtector.TryUnprotect(request.ProtectedCookie, out var ticket) || ticket is null)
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
            var token = await _googleTokenService
                .ExchangeCodeAsync(request.Code, ticket.CodeVerifier, cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(token.AccessToken))
            {
                return OAuthCallbackFeedback.BuildRedirect(
                    OAuthCallbackFeedback.StatusFailed,
                    OAuthCallbackFeedback.ReasonExchange);
            }

            var lifetimeSeconds = token.ExpiresIn > 0 ? token.ExpiresIn : 3600;
            var expiresAtUtc = _timeProvider.GetUtcNow().UtcDateTime.AddSeconds(lifetimeSeconds);

            await _tokenStorage.StoreTokensAsync(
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

        var (accessToken, refreshToken, _) = await _tokenStorage
            .GetTokensAsync(userId, cancellationToken)
            .ConfigureAwait(false);

        var tokenToRevoke = !string.IsNullOrWhiteSpace(refreshToken)
            ? refreshToken
            : accessToken;

        if (!string.IsNullOrWhiteSpace(tokenToRevoke))
        {
            try
            {
                await _googleTokenService.RevokeAsync(tokenToRevoke, cancellationToken).ConfigureAwait(false);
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

        await _tokenStorage.ClearTokensAsync(userId, cancellationToken).ConfigureAwait(false);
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

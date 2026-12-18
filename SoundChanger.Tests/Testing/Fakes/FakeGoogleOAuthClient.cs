using SoundChanger.Core.OAuth;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Tests.Testing.Fakes;

internal sealed class FakeGoogleOAuthClient : IGoogleOAuthClient
{
    private int _exchangeCalls;
    private int _refreshCalls;
    private int _revokeCalls;

    public int ExchangeCalls => Volatile.Read(ref _exchangeCalls);
    public int RefreshCalls => Volatile.Read(ref _refreshCalls);
    public int RevokeCalls => Volatile.Read(ref _revokeCalls);

    public string? LastCode { get; private set; }
    public string? LastCodeVerifier { get; private set; }
    public string? LastRedirectUri { get; private set; }
    public string? LastRefreshToken { get; private set; }
    public string? LastRevokedToken { get; private set; }

    public GoogleTokenResponse? ExchangeResult { get; set; }
    public GoogleTokenResponse? RefreshResult { get; set; }
    public Func<string, CancellationToken, Task<GoogleTokenResponse>>? OnRefresh { get; set; }
    public Func<string, CancellationToken, Task>? OnRevoke { get; set; }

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
        Interlocked.Increment(ref _exchangeCalls);
        LastCode = code;
        LastCodeVerifier = codeVerifier;
        LastRedirectUri = redirectUri;
        return Task.FromResult(ExchangeResult ?? new GoogleTokenResponse
        {
            AccessToken = $"exchange-{code}",
            RefreshToken = $"refresh-{code}",
            ExpiresInSeconds = 3600
        });
    }

    public Task<GoogleTokenResponse> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _refreshCalls);
        LastRefreshToken = refreshToken;

        if (OnRefresh is not null)
        {
            return OnRefresh(refreshToken, cancellationToken);
        }

        return Task.FromResult(RefreshResult ?? new GoogleTokenResponse
        {
            AccessToken = "refreshed-access",
            RefreshToken = refreshToken,
            ExpiresInSeconds = 3600
        });
    }

    public Task RevokeAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _revokeCalls);
        LastRevokedToken = token;

        return OnRevoke is not null
            ? OnRevoke(token, cancellationToken)
            : Task.CompletedTask;
    }
}

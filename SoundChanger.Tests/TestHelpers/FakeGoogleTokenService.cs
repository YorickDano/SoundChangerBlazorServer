using SoundChanger.Core.Models;
using SoundChanger.Core.Services.Interfaces;

namespace SoundChanger.Tests.TestHelpers;

internal sealed class FakeGoogleTokenService : IGoogleTokenService
{
    public int ExchangeCalls { get; private set; }
    public int RefreshCalls { get; private set; }
    public string? LastRefreshToken { get; private set; }
    public GoogleTokenResponse? RefreshResult { get; set; }

    public Task<GoogleTokenResponse> ExchangeCodeAsync(
        string code,
        CancellationToken cancellationToken = default)
    {
        ExchangeCalls++;
        return Task.FromResult(new GoogleTokenResponse
        {
            AccessToken = $"exchange-{code}",
            ExpiresIn = 3600
        });
    }

    public Task<GoogleTokenResponse> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        RefreshCalls++;
        LastRefreshToken = refreshToken;
        return Task.FromResult(RefreshResult ?? new GoogleTokenResponse
        {
            AccessToken = "refreshed-access",
            RefreshToken = refreshToken,
            ExpiresIn = 3600
        });
    }
}

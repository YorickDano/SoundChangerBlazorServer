namespace SoundChanger.Core.OAuth;

public sealed record OAuthFlowTicket(
    string State,
    string CodeVerifier,
    string UserId,
    DateTimeOffset ExpiresAtUtc,
    string? RedirectUri = null);

namespace SoundChanger.Core.OAuth;

public sealed record OAuthFlowTicket(
    string State,
    string CodeVerifier,
    string UserId,
    DateTimeOffset ExpiresAtUtc);

public interface IOAuthFlowProtector
{
    TimeSpan DefaultLifetime { get; }

    string Protect(OAuthFlowTicket ticket);

    bool TryUnprotect(string? protectedValue, out OAuthFlowTicket? ticket);
}

using System.Diagnostics.CodeAnalysis;

namespace SoundChanger.Core.OAuth;

public interface IOAuthFlowProtector
{
    TimeSpan DefaultLifetime { get; }

    string Protect(OAuthFlowTicket ticket);

    bool TryUnprotect(string? protectedValue, [NotNullWhen(true)] out OAuthFlowTicket? ticket);
}

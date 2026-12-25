using SoundChanger.Core.Services;

namespace SoundChanger.Infrastructure.OAuth;

/// <summary>
/// Thrown when the caller's YouTube Music OAuth grant is missing, revoked, or lacks required scopes
/// and the user must reconnect their YouTube account.
/// </summary>
public sealed class YoutubeReauthorizationRequiredException : UserFacingException
{
    private const string DefaultMessage = "Reconnect your YouTube account to continue.";

    public const string ReasonNoTokens = "no_tokens";
    public const string ReasonInvalidGrant = "invalid_grant";
    public const string ReasonRevoked = "revoked";
    public const string ReasonScope = "scope";

    public YoutubeReauthorizationRequiredException(string reason)
        : base(DefaultMessage)
    {
        Reason = reason;
    }

    public YoutubeReauthorizationRequiredException(string reason, Exception innerException)
        : base(DefaultMessage, innerException)
    {
        Reason = reason;
    }

    public string Reason { get; }
}

namespace SoundChanger.Infrastructure.OAuth;

/// <summary>
/// Thrown when Google's OAuth 2.0 token or revocation endpoint returns an error response.
/// Derives from <see cref="InvalidOperationException"/> for compatibility with callers
/// handling generic OAuth transport failures.
/// </summary>
public sealed class GoogleOAuthException : InvalidOperationException
{
    public GoogleOAuthException(string message, string? oauthError = null, Exception? innerException = null)
        : base(message, innerException)
    {
        OAuthError = oauthError;
    }

    public string? OAuthError { get; }

    public bool IsInvalidGrant =>
        string.Equals(OAuthError, "invalid_grant", StringComparison.OrdinalIgnoreCase);
}

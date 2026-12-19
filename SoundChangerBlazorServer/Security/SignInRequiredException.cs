using SoundChanger.Core.Services;

namespace SoundChangerBlazorServer.Security;

/// <summary>
/// Thrown when an anonymous guest triggers an action that requires sign-in
/// (such as downloads or exports when <c>Access:RequireSignInForDownloads</c> is enabled).
/// </summary>
public sealed class SignInRequiredException : UserFacingException
{
    public SignInRequiredException(string message)
        : base(message)
    {
    }

    public static SignInRequiredException ForDownloadsAndExports() =>
        new("Please sign in with Google to download or export audio.");
}

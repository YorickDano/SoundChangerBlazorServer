namespace SoundChangerBlazorServer.Security;

public static class AuthConstants
{
    public const string WorkspaceKeyClaim = "sc:workspace_key";
    public const string CookiesUnavailableClaim = "sc:cookies_unavailable";
    public const string AvatarUrlClaim = "sc:avatar";
    public const string ClientIpClaim = "sc:client_ip";

    public const string GuestWorkspaceCookieName = "sc_ws";
    public const string AuthCookieName = "sc_auth";
    public const string YoutubeOAuthCookieName = "sc_yt_oauth";

    public const string GuestWorkspaceCookieProtectorPurpose = "SoundChanger.WorkspaceCookie.v1";
    public const string AppAccessPolicyName = "AppAccess";
}

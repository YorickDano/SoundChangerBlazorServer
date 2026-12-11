namespace SoundChangerBlazorServer.Security;

public static class WorkspaceClaims
{
    public const string WorkspaceKey = "sc:workspace_key";
    public const string CookiesUnavailable = "sc:cookies_unavailable";
    public const string AvatarUrl = "sc:avatar";
    public const string ClientIp = "sc:client_ip";
    public const string WorkspaceCookieName = "sc_ws";
    public const string AuthCookieName = "sc_auth";
    public const string YoutubeOAuthCookieName = "sc_yt_oauth";
    public const string WorkspaceCookieProtectorPurpose = "SoundChanger.WorkspaceCookie.v1";
    public const string AppAccessPolicyName = "AppAccess";
}

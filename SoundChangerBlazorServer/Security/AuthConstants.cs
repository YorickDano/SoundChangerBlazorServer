namespace SoundChangerBlazorServer.Security;

public static class AuthConstants
{
    public const string WorkspaceKeyClaim = "sc:workspace_key";
    public const string CookiesUnavailableClaim = "sc:cookies_unavailable";
    public const string AvatarUrlClaim = "sc:avatar";
    public const string ClientIpClaim = "sc:client_ip";

    public const string HostPrefix = "__Host-";
    public const string SecurePrefix = "__Secure-";

    public const string GuestWorkspaceCookieName = "sc_ws";
    public const string AuthCookieName = "sc_auth";
    public const string YoutubeOAuthCookieName = "sc_yt_oauth";
    public const string AntiforgeryCookieName = "sc_af";
    public const string GoogleCorrelationCookieName = "sc_google_corr";

    public const string GuestWorkspaceCookieProtectorPurpose = "SoundChanger.WorkspaceCookie.v1";
    public const string AppAccessPolicyName = "AppAccess";

    public static string GetGuestWorkspaceCookieName(bool isDevelopment) =>
        isDevelopment ? GuestWorkspaceCookieName : HostPrefix + GuestWorkspaceCookieName;

    public static string GetAuthCookieName(bool isDevelopment) =>
        isDevelopment ? AuthCookieName : HostPrefix + AuthCookieName;

    public static string GetYoutubeOAuthCookieName(bool isDevelopment) =>
        isDevelopment ? YoutubeOAuthCookieName : SecurePrefix + YoutubeOAuthCookieName;

    public static string GetGoogleCorrelationCookieName(bool isDevelopment) =>
        isDevelopment ? GoogleCorrelationCookieName : SecurePrefix + GoogleCorrelationCookieName;
}

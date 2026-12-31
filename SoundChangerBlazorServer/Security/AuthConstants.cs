namespace SoundChangerBlazorServer.Security;

public static class AuthConstants
{
    public const string WorkspaceKeyClaim = "sc:workspace_key";
    public const string CookiesUnavailableClaim = "sc:cookies_unavailable";
    public const string AvatarUrlClaim = "sc:avatar";
    public const string ClientIpClaim = "sc:client_ip";
    public const string AuthTimeClaim = "sc:auth_time";

    public const string HostPrefix = "__Host-";
    public const string SecurePrefix = "__Secure-";

    public const string GuestWorkspaceCookieName = "sc_ws";
    public const string AuthCookieName = "sc_auth";
    public const string AntiforgeryCookieName = "sc_af";
    public const string GoogleCorrelationCookieName = "sc_google_corr";
    public const string YoutubeCorrelationCookieName = "sc_yt_corr";

    public const string YoutubeConsentScheme = "YoutubeConsent";
    public const string YoutubeConsentUserIdItem = "yt_uid";

    public const string GuestWorkspaceCookieProtectorPurpose = "SoundChanger.WorkspaceCookie.v1";
    public const string AppAccessPolicyName = "AppAccess";
    public const string LogoutPath = "/auth/logout";
    public const string UnconfiguredErrorReason = "unconfigured";
    public const string LocalLogoutOnlyReason = "local-logout-only";

    public static string GetGuestWorkspaceCookieName(bool isDevelopment) =>
        isDevelopment ? GuestWorkspaceCookieName : HostPrefix + GuestWorkspaceCookieName;

    public static string GetAntiforgeryCookieName(bool isDevelopment) =>
        isDevelopment ? AntiforgeryCookieName : HostPrefix + AntiforgeryCookieName;

    public static string GetAuthCookieName(bool isDevelopment) =>
        isDevelopment ? AuthCookieName : HostPrefix + AuthCookieName;

    public static string GetGoogleCorrelationCookieName(bool isDevelopment) =>
        isDevelopment ? GoogleCorrelationCookieName : SecurePrefix + GoogleCorrelationCookieName;

    public static string GetYoutubeCorrelationCookieName(bool isDevelopment) =>
        isDevelopment ? YoutubeCorrelationCookieName : SecurePrefix + YoutubeCorrelationCookieName;

    public static string FormatGoogleUserId(string subject) =>
        subject.StartsWith("google:", StringComparison.Ordinal) ? subject : "google:" + subject;
}

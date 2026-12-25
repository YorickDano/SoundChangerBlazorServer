namespace SoundChangerBlazorServer.Services.OAuth;

public static class OAuthCallbackFeedback
{
    public const string AuthParam = "auth";
    public const string ReasonParam = "reason";

    public const string StatusOk = "ok";
    public const string StatusDisconnected = "disconnected";
    public const string StatusFailed = "failed";

    public const string ReasonState = "state";
    public const string ReasonSignIn = "signin";
    public const string ReasonDenied = "denied";
    public const string ReasonExchange = "exchange";
    public const string ReasonConfig = "config";
    public const string ReasonScope = "scope";
    public const string ReasonAccount = "account";

    public static string BuildRedirect(string status, string? reason = null) =>
        string.IsNullOrWhiteSpace(reason)
            ? $"/youtubemusic?{AuthParam}={Uri.EscapeDataString(status)}"
            : $"/youtubemusic?{AuthParam}={Uri.EscapeDataString(status)}&{ReasonParam}={Uri.EscapeDataString(reason)}";
}

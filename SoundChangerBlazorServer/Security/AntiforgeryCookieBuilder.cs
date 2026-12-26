namespace SoundChangerBlazorServer.Security;

/// <summary>
/// CookieSecurePolicy.Always makes ASP.NET reject token generation on HTTP, including
/// the loopback Docker host. Enforce Secure on the emitted cookie instead.
/// </summary>
internal sealed class AntiforgeryCookieBuilder : CookieBuilder
{
    public required bool ForceSecure { get; init; }

    public override CookieOptions Build(HttpContext context, DateTimeOffset expiresFrom)
    {
        var cookie = base.Build(context, expiresFrom);
        cookie.Secure |= ForceSecure;
        return cookie;
    }
}

using Microsoft.AspNetCore.Antiforgery;

namespace SoundChangerBlazorServer.Security;

public static class AntiforgeryExtensions
{
    public static async Task<bool> TryValidateRequestAsync(
        this IAntiforgery antiforgery,
        HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(antiforgery);
        ArgumentNullException.ThrowIfNull(httpContext);

        try
        {
            await antiforgery.ValidateRequestAsync(httpContext).ConfigureAwait(false);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }
}

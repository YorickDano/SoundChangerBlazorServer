using Microsoft.AspNetCore.Antiforgery;

namespace SoundChangerBlazorServer.Security;

public static class AntiforgeryHelper
{
    public static async Task<bool> ValidateAsync(
        HttpContext httpContext,
        IAntiforgery antiforgery)
    {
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

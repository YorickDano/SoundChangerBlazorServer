using SoundChanger.Core.Tenancy;
using SoundChangerBlazorServer.Security;

namespace SoundChangerBlazorServer.Endpoints;

public static class MediaEndpoints
{
    public static IEndpointRouteBuilder MapMediaEndpoints(
        this IEndpointRouteBuilder endpoints,
        bool requireSignIn)
    {
        var route = endpoints.MapGet("/media/{fileName}", (
            string fileName,
            HttpContext httpContext,
            IUserWorkspaceManager workspaceManager) =>
        {
            var user = CurrentUserClaims.TryRead(httpContext.User);
            if (user is null)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var extension = Path.GetExtension(fileName).ToLowerInvariant();
            var contentType = extension switch
            {
                ".mp3" => "audio/mpeg",
                ".wav" => "audio/wav",
                _ => null
            };

            if (contentType is null)
            {
                return Results.NotFound();
            }

            var fullPath = workspaceManager.ResolveFilePath(user.WorkspaceKey, fileName);
            if (fullPath is null)
            {
                return Results.NotFound();
            }

            httpContext.Response.Headers.CacheControl = "private, no-store";
            httpContext.Response.Headers.XContentTypeOptions = "nosniff";

            return Results.File(fullPath, contentType, enableRangeProcessing: true);
        });

        if (requireSignIn)
        {
            route.RequireAuthorization(AuthConstants.AppAccessPolicyName);
        }

        return endpoints;
    }
}

using SoundChanger.Core.Options;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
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
            AudioStorageOptions storage,
            IUserWorkspaceManager workspaceManager) =>
        {
            var snapshot = UserContextClaimsReader.TryFromPrincipal(httpContext.User);
            if (snapshot is null || !WorkspaceKey.IsValid(snapshot.WorkspaceKey))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (string.IsNullOrWhiteSpace(fileName)
                || fileName != Path.GetFileName(fileName)
                || fileName.Contains('\0'))
            {
                return Results.NotFound();
            }

            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            var contentType = ext switch
            {
                ".mp3" => "audio/mpeg",
                ".wav" => "audio/wav",
                _ => null
            };

            if (contentType is null)
            {
                return Results.NotFound();
            }

            var workspaceRoot = Path.Combine(storage.RootPath, snapshot.WorkspaceKey);
            var fullPath = Path.GetFullPath(Path.Combine(workspaceRoot, fileName));

            if (!WorkspacePathGuard.IsWithinRoot(workspaceRoot, fullPath) || !File.Exists(fullPath))
            {
                return Results.NotFound();
            }

            if (workspaceManager.TryGet(snapshot.WorkspaceKey, out var workspace))
            {
                workspace?.MarkActive();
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

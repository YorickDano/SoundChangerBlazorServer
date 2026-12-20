using System.Globalization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using SoundChanger.Core.Options;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;
using SoundChanger.Core.Utils;
using SoundChangerBlazorServer.Security;
using SoundChangerBlazorServer.Services;
using SoundChangerBlazorServer.Utils;

namespace SoundChangerBlazorServer.Endpoints;

public static class MediaEndpoints
{
    private const string FileNameHeader = "X-File-Name";

    public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/media/{fileName}", (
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

        endpoints.MapPost("/media/upload", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            ActionRateLimiter rateLimiter,
            AudioLimitsOptions limits,
            IUserWorkspaceManager workspaceManager,
            AudioUploadService uploadService,
            ILoggerFactory loggerFactory) =>
        {
            var user = CurrentUserClaims.TryRead(httpContext.User);
            if (user is null)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!await antiforgery.TryValidateRequestAsync(httpContext).ConfigureAwait(false))
            {
                return Results.BadRequest(new { error = "Invalid or expired security token. Refresh the page and try again." });
            }

            try
            {
                rateLimiter.EnsureAllowed(RateLimitedAction.Upload, user);
            }
            catch (UserFacingException ex)
            {
                if (ex.RetryAfter is { } wait && wait > TimeSpan.Zero)
                {
                    httpContext.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                }

                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (httpContext.Request.ContentLength is not { } contentLength)
            {
                return Results.Json(
                    new { error = UserFacingException.UnreadableAudio().Message },
                    statusCode: StatusCodes.Status411LengthRequired);
            }

            if (contentLength <= 0)
            {
                return Results.Json(
                    new { error = UserFacingException.UnreadableAudio().Message },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (contentLength > limits.MaxUploadBytes)
            {
                return Results.Json(
                    new { error = UserFacingException.UploadTooLarge(limits.MaxUploadBytes).Message },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            var maxBodyFeature = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (maxBodyFeature is { IsReadOnly: false })
            {
                maxBodyFeature.MaxRequestBodySize = limits.MaxUploadBytes;
            }

            var rawHeader = httpContext.Request.Headers[FileNameHeader].FirstOrDefault();
            var decodedName = string.IsNullOrWhiteSpace(rawHeader)
                ? "upload.bin"
                : Uri.UnescapeDataString(rawHeader);
            var safeFileName = Path.GetFileName(decodedName);
            if (string.IsNullOrWhiteSpace(safeFileName))
            {
                safeFileName = "upload.bin";
            }

            var logger = loggerFactory.CreateLogger(typeof(MediaEndpoints).FullName!);
            try
            {
                var workspace = workspaceManager.GetOrCreate(user.WorkspaceKey, user.ClientIp);
                var stored = await uploadService.SaveUploadAsync(
                    workspace,
                    safeFileName,
                    contentLength,
                    httpContext.Request.Body,
                    httpContext.RequestAborted).ConfigureAwait(false);

                return Results.Ok(new { trackId = stored.Id });
            }
            catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
            catch (UserFacingException ex)
            {
                var statusCode = ex.IsPayloadTooLarge
                    ? StatusCodes.Status413PayloadTooLarge
                    : StatusCodes.Status400BadRequest;
                return Results.Json(new { error = ex.Message }, statusCode: statusCode);
            }
            catch (IOException ex)
            {
                var message = UiErrorFormatting.WithCorrelationId(
                    "Could not read the selected file. Make sure it is within the size limit and accessible.",
                    out var correlationId);
                logger.LogWarning(ex, "Upload failed ({FileSummary}, ref: {CorrelationId}).", LogRedaction.Summarize(safeFileName), correlationId);
                return Results.Json(new { error = message }, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex)
            {
                var message = UiErrorFormatting.WithCorrelationId(
                    "Could not open the selected file. Please choose a valid audio file.",
                    out var correlationId);
                logger.LogWarning(ex, "Failed to upload or convert file ({FileSummary}, ref: {CorrelationId}).", LogRedaction.Summarize(safeFileName), correlationId);
                return Results.Json(new { error = message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        return endpoints;
    }
}

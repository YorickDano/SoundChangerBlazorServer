using System.Globalization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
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
    private const string ServerBusyRetryAfterSeconds = "5";

    public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/media/covers/{id}", (string id, HttpContext context, IUserWorkspaceManager manager) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            var user = CurrentUserClaims.TryRead(context.User);
            if (user is null)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!manager.TryGet(user.WorkspaceKey, out var workspace)
                || workspace?.AudioService.FindCover(id) is not { } cover)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "private, max-age=86400, immutable";
            return Results.Bytes(cover.Jpeg, "image/jpeg", entityTag: new EntityTagHeaderValue($"\"{cover.Id}\""));
        });

        endpoints.MapGet("/media/{fileName}", (
            string fileName,
            HttpContext httpContext,
            IUserWorkspaceManager workspaceManager) =>
        {
            if (!TryResolveMediaFile(fileName, httpContext, workspaceManager, out var resolved, out var errorResult))
            {
                return errorResult!;
            }

            return Results.File(resolved.FullPath, resolved.ContentType, enableRangeProcessing: true);
        });

        endpoints.MapGet("/media/{fileName}/peaks", async (
            string fileName,
            HttpContext httpContext,
            IUserWorkspaceManager workspaceManager,
            WaveformPeaksService peaksService,
            ILoggerFactory loggerFactory) =>
        {
            if (!TryResolveMediaFile(fileName, httpContext, workspaceManager, out var resolved, out var errorResult))
            {
                return errorResult!;
            }

            try
            {
                var peaks = await peaksService.GetPeaksAsync(
                    resolved.FullPath,
                    resolved.WorkspaceKey,
                    cancellationToken: httpContext.RequestAborted).ConfigureAwait(false);

                return Results.Bytes(peaks, "application/octet-stream");
            }
            catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
            catch (FileNotFoundException)
            {
                return Results.NotFound();
            }
            catch (UserFacingException ex)
            {
                if (ex.IsServerBusy)
                {
                    return ServerBusyResult(httpContext, ex.Message);
                }

                var statusCode = ex.IsTimeout
                    ? StatusCodes.Status504GatewayTimeout
                    : StatusCodes.Status422UnprocessableEntity;
                return Results.Json(new { error = ex.Message }, statusCode: statusCode);
            }
            catch (Exception ex)
            {
                var logger = loggerFactory.CreateLogger(typeof(MediaEndpoints).FullName!);
                logger.LogWarning(
                    ex,
                    "Failed to extract waveform peaks ({FileSummary}).",
                    LogRedaction.Summarize(fileName));
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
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
            catch (Exception ex)
            {
                return MapUploadFailure(ex, httpContext, logger, safeFileName);
            }
        });

        return endpoints;
    }

    internal static IResult MapUploadFailure(
        Exception ex,
        HttpContext httpContext,
        ILogger logger,
        string safeFileName) => ex switch
    {
        UserFacingException { IsServerBusy: true } busy => ServerBusyResult(httpContext, busy.Message),
        UserFacingException { IsTimeout: true } timeout => Results.Json(
            new { error = timeout.Message },
            statusCode: StatusCodes.Status504GatewayTimeout),
        UserFacingException userFacing => Results.Json(
            new { error = userFacing.Message },
            statusCode: userFacing.IsPayloadTooLarge
                ? StatusCodes.Status413PayloadTooLarge
                : StatusCodes.Status400BadRequest),
        BadHttpRequestException badRequest => BadUploadRequestResult(badRequest, logger, safeFileName),
        IOException ioEx => StorageIoFailureResult(ioEx, logger, safeFileName),
        _ => UnexpectedUploadFailureResult(ex, logger, safeFileName)
    };

    private static IResult ServerBusyResult(HttpContext httpContext, string message)
    {
        httpContext.Response.Headers.RetryAfter = ServerBusyRetryAfterSeconds;
        return Results.Json(new { error = message }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static IResult BadUploadRequestResult(BadHttpRequestException ex, ILogger logger, string safeFileName)
    {
        logger.LogInformation(
            ex,
            "Upload request rejected ({FileSummary}, status {StatusCode}).",
            LogRedaction.Summarize(safeFileName),
            ex.StatusCode);
        return Results.Json(
            new { error = "The upload was interrupted or exceeded the size limit." },
            statusCode: ex.StatusCode);
    }

    private static IResult StorageIoFailureResult(IOException ex, ILogger logger, string safeFileName)
    {
        var message = UiErrorFormatting.WithCorrelationId(
            "Could not save the file. Please try again later.",
            out var correlationId);
        logger.LogError(
            ex,
            "Upload failed due to storage I/O error ({FileSummary}, ref: {CorrelationId}).",
            LogRedaction.Summarize(safeFileName),
            correlationId);
        return Results.Json(new { error = message }, statusCode: StatusCodes.Status500InternalServerError);
    }

    private static IResult UnexpectedUploadFailureResult(Exception ex, ILogger logger, string safeFileName)
    {
        var message = UiErrorFormatting.WithCorrelationId(
            "Could not open the selected file. Please choose a valid audio file.",
            out var correlationId);
        logger.LogWarning(
            ex,
            "Failed to upload or convert file ({FileSummary}, ref: {CorrelationId}).",
            LogRedaction.Summarize(safeFileName),
            correlationId);
        return Results.Json(new { error = message }, statusCode: StatusCodes.Status500InternalServerError);
    }

    private static bool TryResolveMediaFile(
        string fileName,
        HttpContext httpContext,
        IUserWorkspaceManager workspaceManager,
        out ResolvedMediaFile resolved,
        out IResult? errorResult)
    {
        resolved = default;
        httpContext.Response.Headers.CacheControl = "private, no-store";

        var user = CurrentUserClaims.TryRead(httpContext.User);
        if (user is null)
        {
            errorResult = Results.StatusCode(StatusCodes.Status403Forbidden);
            return false;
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
            errorResult = Results.NotFound();
            return false;
        }

        var fullPath = workspaceManager.ResolveFilePath(user.WorkspaceKey, fileName);
        if (fullPath is null)
        {
            errorResult = Results.NotFound();
            return false;
        }

        resolved = new ResolvedMediaFile(fullPath, contentType, user.WorkspaceKey);
        errorResult = null;
        return true;
    }

    private readonly record struct ResolvedMediaFile(string FullPath, string ContentType, string WorkspaceKey);
}

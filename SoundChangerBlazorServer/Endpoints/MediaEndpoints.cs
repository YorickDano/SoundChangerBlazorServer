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
    private const string CacheControlPrivateNoStore = "private, no-store";
    private const string CacheControlPrivateNoCache = "private, no-cache";
    private const string AudioETagPrefix = "a";
    private const int PeaksFormatVersion = 1;

    public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/media/covers/{id}", (string id, HttpContext context, IUserWorkspaceManager manager) =>
        {
            context.Response.Headers.CacheControl = CacheControlPrivateNoStore;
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

            // Switch from private, no-store to private, no-cache only for cacheable success/304 responses;
            // error statuses (e.g. 416 Range Not Satisfiable, 412 Precondition Failed) retain private, no-store.
            httpContext.Response.OnStarting(static state =>
            {
                var response = (HttpResponse)state;
                if (response.StatusCode is StatusCodes.Status200OK
                    or StatusCodes.Status206PartialContent
                    or StatusCodes.Status304NotModified)
                {
                    response.Headers.CacheControl = CacheControlPrivateNoCache;
                }

                return Task.CompletedTask;
            }, httpContext.Response);

            return Results.File(
                resolved.FullPath,
                resolved.ContentType,
                lastModified: resolved.File.LastWriteTimeUtc,
                entityTag: MediaETag(resolved.File, AudioETagPrefix),
                enableRangeProcessing: true);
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

            var etag = MediaETag(resolved.File, $"p{PeaksFormatVersion}");
            var ifNoneMatch = httpContext.Request.GetTypedHeaders().IfNoneMatch;
            if (ifNoneMatch.Count > 0
                && ifNoneMatch.Any(tag =>
                    tag.Equals(EntityTagHeaderValue.Any)
                    || tag.Compare(etag, useStrongComparison: false)))
            {
                httpContext.Response.Headers.CacheControl = CacheControlPrivateNoCache;
                var responseHeaders = httpContext.Response.GetTypedHeaders();
                responseHeaders.ETag = etag;
                responseHeaders.LastModified = resolved.File.LastWriteTimeUtc;
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            try
            {
                var peaks = await peaksService.GetPeaksAsync(
                    resolved.FullPath,
                    resolved.WorkspaceKey,
                    cancellationToken: httpContext.RequestAborted).ConfigureAwait(false);

                httpContext.Response.Headers.CacheControl = CacheControlPrivateNoCache;
                return Results.Bytes(
                    peaks,
                    "application/octet-stream",
                    lastModified: resolved.File.LastWriteTimeUtc,
                    entityTag: etag);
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
                if (ex.InnerException is { } cause)
                {
                    var logger = loggerFactory.CreateLogger(typeof(MediaEndpoints).FullName!);
                    logger.LogWarning(
                        "Audio could not be read ({FileSummary}, {CauseType}).",
                        LogRedaction.Summarize(fileName),
                        cause.GetType().Name);
                }

                if (ex.StatusCode == StatusCodes.Status503ServiceUnavailable)
                {
                    return ServerBusyResult(httpContext, ex.Message);
                }

                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
            catch (Exception ex)
            {
                var logger = loggerFactory.CreateLogger(typeof(MediaEndpoints).FullName!);
                logger.LogWarning(
                    "Failed to extract waveform peaks ({FileSummary}, {FailureType}).",
                    LogRedaction.Summarize(fileName), ex.GetType().Name);
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
        });

        endpoints.MapPost("/media/upload", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            ActionRateLimiter rateLimiter,
            AudioLimitsOptions limits,
            IUserWorkspaceManager workspaceManager,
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
                // Used solely for the waiting indicator in the originating Studio tab.
                var uploadId = Guid.TryParseExact(httpContext.Request.Headers["X-Upload-Id"], "D", out var id)
                    ? id : (Guid?)null;
                var stored = await workspace.AudioService.ImportUploadAsync(
                    safeFileName,
                    contentLength,
                    httpContext.Request.Body,
                    httpContext.RequestAborted,
                    uploadId).ConfigureAwait(false);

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
        string safeFileName)
    {
        if (ex is UserFacingException { InnerException: { } cause })
        {
            logger.LogWarning(
                "Upload audio could not be read ({FileSummary}, {CauseType}).",
                LogRedaction.Summarize(safeFileName),
                cause.GetType().Name);
        }

        return ex switch
        {
            UserFacingException { StatusCode: StatusCodes.Status503ServiceUnavailable } busy =>
                ServerBusyResult(httpContext, busy.Message),
            UserFacingException userFacing => Results.Json(
                new { error = userFacing.Message },
                statusCode: userFacing.StatusCode),
            BadHttpRequestException badRequest => BadUploadRequestResult(badRequest, logger, safeFileName),
            IOException ioEx => StorageIoFailureResult(ioEx, logger, safeFileName),
            _ => UnexpectedUploadFailureResult(ex, logger, safeFileName)
        };
    }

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
            "Upload failed due to storage I/O error ({FileSummary}, {FailureType}, ref: {CorrelationId}).",
            LogRedaction.Summarize(safeFileName), ex.GetType().Name,
            correlationId);
        return Results.Json(new { error = message }, statusCode: StatusCodes.Status500InternalServerError);
    }

    private static IResult UnexpectedUploadFailureResult(Exception ex, ILogger logger, string safeFileName)
    {
        var message = UiErrorFormatting.WithCorrelationId(
            "Could not open the selected file. Please choose a valid audio file.",
            out var correlationId);
        logger.LogWarning(
            "Failed to upload or convert file ({FileSummary}, {FailureType}, ref: {CorrelationId}).",
            LogRedaction.Summarize(safeFileName), ex.GetType().Name,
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
        httpContext.Response.Headers.CacheControl = CacheControlPrivateNoStore;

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
            ".flac" => "audio/flac",
            ".m4a" => "audio/mp4",
            ".ogg" or ".opus" => "audio/ogg",
            ".webm" => "audio/webm",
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

        var fileInfo = new FileInfo(fullPath);
        if (!fileInfo.Exists)
        {
            errorResult = Results.NotFound();
            return false;
        }

        resolved = new ResolvedMediaFile(fullPath, fileInfo, contentType, user.WorkspaceKey);
        errorResult = null;
        return true;
    }

    private static EntityTagHeaderValue MediaETag(FileInfo file, string kind) =>
        new($"\"{kind}-{file.LastWriteTimeUtc.Ticks:x}-{file.Length:x}\"");

    private readonly record struct ResolvedMediaFile(string FullPath, FileInfo File, string ContentType, string WorkspaceKey);
}

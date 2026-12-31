using System.Net;
using System.Text;
using System.Text.Json;
using Google;
using Google.Apis.Requests;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Services;
using SoundChanger.Infrastructure.OAuth;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Centralizes YouTube Data API request execution and maps expected upstream
/// <see cref="GoogleApiException"/> responses into user-facing errors,
/// reauthorization prompts, or the daily quota exhaustion latch.
/// </summary>
internal static class YoutubeApiErrors
{
    public const string UnavailableMessage = "YouTube is temporarily unavailable on this server.";

    public static async Task<T> ExecuteMappedAsync<T>(
        this ClientServiceRequest<T> request,
        YoutubeQuotaBudget quota,
        ILogger logger,
        bool userScoped,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(logger);

        quota.ThrowIfExhausted();

        try
        {
            return await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleApiException ex)
        {
            var mapped = Map(ex, quota, logger, userScoped);
            if (mapped is null)
            {
                throw;
            }

            throw mapped;
        }
    }

    internal static Exception? Map(
        GoogleApiException ex,
        YoutubeQuotaBudget quota,
        ILogger logger,
        bool userScoped)
    {
        ArgumentNullException.ThrowIfNull(ex);
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(logger);

        var checkServerKey = !userScoped && ex.HttpStatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden;
        if (ex.Error?.Errors is { Count: > 0 } errors)
        {
            foreach (var entry in errors)
            {
                if (checkServerKey && entry?.Reason is "keyInvalid" or "keyExpired" or "accessNotConfigured" or "ipRefererBlocked")
                {
                    return RejectServerKey(logger, entry.Reason);
                }

                var mapped = MapReason(ex, entry?.Reason, quota, logger, userScoped);
                if (mapped is not null)
                {
                    return mapped;
                }
            }
        }

        // Prefer legacy quota and permission reasons. Google can report a rejected
        // server key as a generic badRequest with the actual reason in error.details.
        if (checkServerKey && ex.Error is { } error && ServerKeyRejectionReason(error) is { } reason)
        {
            return RejectServerKey(logger, reason);
        }

        return MapReason(ex, reason: null, quota, logger, userScoped);
    }

    private static string? ServerKeyRejectionReason(RequestError error)
    {
        if (string.IsNullOrWhiteSpace(error.ErrorResponseContent))
        {
            return FromMessage(error);
        }

        try
        {
            using var doc = JsonDocument.Parse(error.ErrorResponseContent);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("error", out var body) || body.ValueKind != JsonValueKind.Object ||
                !body.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var detail in details.EnumerateArray())
            {
                if (detail.ValueKind != JsonValueKind.Object || !detail.TryGetProperty("reason", out var value) ||
                    value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var reason = value.GetString();
                if (reason is "API_KEY_INVALID" or "API_KEY_SERVICE_BLOCKED" or "API_KEY_HTTP_REFERRER_BLOCKED"
                    or "API_KEY_IP_ADDRESS_BLOCKED" or "SERVICE_DISABLED")
                {
                    return reason;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException
            or ArgumentException { InnerException: EncoderFallbackException })
        {
            // Invalid UTF-16 fails during Parse for raw text and during GetString for escapes.
            return FromMessage(error);
        }

        static string? FromMessage(RequestError error) =>
            error.Message?.StartsWith("API key not valid", StringComparison.Ordinal) == true ? "API_KEY_INVALID" : null;
    }

    private static UserFacingException RejectServerKey(ILogger logger, string reason)
    {
        // The upstream exception can include the key when formatted by a caller.
        logger.LogError("YouTube Data API rejected the server API key ({Reason}).", reason);
        return new UserFacingException(UnavailableMessage);
    }

    private static Exception? MapReason(
        GoogleApiException ex,
        string? reason,
        YoutubeQuotaBudget quota,
        ILogger logger,
        bool userScoped)
    {
        switch (ex.HttpStatusCode, reason)
        {
            case (HttpStatusCode.Forbidden, "quotaExceeded" or "dailyLimitExceeded"):
                if (quota.MarkExhaustedUntilReset())
                {
                    logger.LogWarning(
                        "YouTube Data API quota exhausted ({Reason}); calls are short-circuited until midnight Pacific Time or restart.",
                        reason);
                }

                return YoutubeQuotaBudget.CreateUpstreamExhaustedException(ex);

            case (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests, "rateLimitExceeded" or "userRateLimitExceeded"):
                return new UserFacingException(UserFacingException.ServerBusyMessage, ex)
                {
                    StatusCode = 503
                };

            case (HttpStatusCode.Unauthorized, _) when userScoped:
                return new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonRevoked, ex);

            case (HttpStatusCode.Forbidden, "insufficientPermissions") when userScoped:
                return new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonScope, ex);

            default:
                return null;
        }
    }
}

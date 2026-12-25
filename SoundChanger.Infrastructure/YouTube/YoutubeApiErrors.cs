using System.Net;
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

        if (ex.Error?.Errors is { Count: > 0 } errors)
        {
            foreach (var entry in errors)
            {
                var mapped = MapReason(ex, entry?.Reason, quota, logger, userScoped);
                if (mapped is not null)
                {
                    return mapped;
                }
            }

            return null;
        }

        return MapReason(ex, reason: null, quota, logger, userScoped);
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
                    IsServerBusy = true
                };

            case (HttpStatusCode.Unauthorized, _) when userScoped:
                return new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonRevoked, ex);

            case (HttpStatusCode.Forbidden, "insufficientPermissions") when userScoped:
                return new YoutubeReauthorizationRequiredException(YoutubeReauthorizationRequiredException.ReasonScope, ex);

            case (HttpStatusCode.BadRequest or HttpStatusCode.Forbidden,
                "keyInvalid" or "keyExpired" or "accessNotConfigured" or "ipRefererBlocked") when !userScoped:
                logger.LogError(ex, "YouTube Data API rejected the server API key ({Reason}).", reason);
                return new UserFacingException(UnavailableMessage, ex);

            default:
                return null;
        }
    }
}

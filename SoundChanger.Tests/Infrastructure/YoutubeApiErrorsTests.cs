using System.Net;
using Google;
using Google.Apis.Requests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using SoundChanger.Core.Services;
using SoundChanger.Infrastructure.OAuth;
using SoundChanger.Infrastructure.Options;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Fakes;

namespace SoundChanger.Tests.Infrastructure;

public class YoutubeApiErrorsTests
{
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "quotaExceeded", false)]
    [InlineData(HttpStatusCode.Forbidden, "dailyLimitExceeded", false)]
    [InlineData(HttpStatusCode.Forbidden, "quotaExceeded", true)]
    public void Map_QuotaExhausted_ReturnsUserFacingAndLatchesBudget(
        HttpStatusCode statusCode,
        string reason,
        bool userScoped)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 18, 0, 0, TimeSpan.Zero));
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 0, clock);
        var logger = Substitute.For<ILogger>();
        var apiException = CreateApiException(statusCode, reason);
        apiException.Error.ErrorResponseContent = """{"error":{"details":[{"reason":"SERVICE_DISABLED"}]}}""";

        var mapped = YoutubeApiErrors.Map(apiException, budget, logger, userScoped);

        var userFacing = Assert.IsType<UserFacingException>(mapped);
        Assert.Contains("daily quota", userFacing.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<UserFacingException>(() => budget.ThrowIfExhausted());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "rateLimitExceeded")]
    [InlineData(HttpStatusCode.TooManyRequests, "userRateLimitExceeded")]
    public void Map_RateLimited_ReturnsServerBusyWithoutLatchingBudget(
        HttpStatusCode statusCode,
        string reason)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 18, 0, 0, TimeSpan.Zero));
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 0, clock);
        var logger = Substitute.For<ILogger>();
        var apiException = CreateApiException(statusCode, reason);

        var mapped = YoutubeApiErrors.Map(apiException, budget, logger, userScoped: false);

        var userFacing = Assert.IsType<UserFacingException>(mapped);
        Assert.Equal(503, userFacing.StatusCode);
        budget.ThrowIfExhausted();
    }

    [Theory]
    [InlineData(true, YoutubeReauthorizationRequiredException.ReasonRevoked)]
    [InlineData(false, null)]
    public void Map_Unauthorized_MapsOnlyWhenUserScoped(bool userScoped, string? expectedReason)
    {
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 0, TimeProvider.System);
        var logger = Substitute.For<ILogger>();
        var apiException = CreateApiException(HttpStatusCode.Unauthorized, "authError");

        var mapped = YoutubeApiErrors.Map(apiException, budget, logger, userScoped);

        if (expectedReason is null)
        {
            Assert.Null(mapped);
        }
        else
        {
            var reauth = Assert.IsType<YoutubeReauthorizationRequiredException>(mapped);
            Assert.Equal(expectedReason, reauth.Reason);
        }
    }

    [Theory]
    [InlineData(true, YoutubeReauthorizationRequiredException.ReasonScope)]
    [InlineData(false, null)]
    public void Map_InsufficientPermissions_MapsOnlyWhenUserScoped(bool userScoped, string? expectedReason)
    {
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 0, TimeProvider.System);
        var logger = Substitute.For<ILogger>();
        var apiException = CreateApiException(HttpStatusCode.Forbidden, "insufficientPermissions");

        var mapped = YoutubeApiErrors.Map(apiException, budget, logger, userScoped);

        if (expectedReason is null)
        {
            Assert.Null(mapped);
        }
        else
        {
            var reauth = Assert.IsType<YoutubeReauthorizationRequiredException>(mapped);
            Assert.Equal(expectedReason, reauth.Reason);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "keyInvalid")]
    [InlineData(HttpStatusCode.BadRequest, "keyExpired")]
    [InlineData(HttpStatusCode.Forbidden, "accessNotConfigured")]
    [InlineData(HttpStatusCode.Forbidden, "ipRefererBlocked")]
    [InlineData(HttpStatusCode.BadRequest, "badRequest", "API_KEY_INVALID")]
    [InlineData(HttpStatusCode.Forbidden, "forbidden", "API_KEY_SERVICE_BLOCKED")]
    [InlineData(HttpStatusCode.Forbidden, "forbidden", "API_KEY_HTTP_REFERRER_BLOCKED")]
    [InlineData(HttpStatusCode.Forbidden, "forbidden", "API_KEY_IP_ADDRESS_BLOCKED")]
    [InlineData(HttpStatusCode.Forbidden, "forbidden", "SERVICE_DISABLED")]
    public void Map_ServerApiKeyRejected_ReturnsUnavailableAndLogsSingleError(
        HttpStatusCode statusCode,
        string reason,
        string? detail = null)
    {
        var apiException = CreateApiException(statusCode, reason);
        apiException.Error.Message = "Server response containing secret-key";
        if (detail is not null)
        {
            apiException.Error.ErrorResponseContent =
                $$$"""{"error":{"details":[null,{"reason":123},{"reason":"{{{detail}}}"}]}}""";
        }

        AssertServerKeyRejected(apiException);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{broken")]
    [InlineData("""{"error":{"details":[{"reason":"\uD800"}]}}""")]
    public void Map_MissingOrInvalidJson_UsesKeyMessagePrefix(string? content)
    {
        var apiException = CreateApiException(HttpStatusCode.BadRequest, "badRequest");
        apiException.Error.Message = "API key not valid. Please pass a valid API key. secret-key";
        apiException.Error.ErrorResponseContent = content;
        AssertServerKeyRejected(apiException);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false, """{"error":{"errors":[{"reason":"badRequest"}]}}""")]
    [InlineData(HttpStatusCode.BadRequest, false, """{"error":{"details":{}}}""")]
    [InlineData(HttpStatusCode.BadRequest, false, """{"error":{"details":[{"reason":"OTHER"}]}}""")]
    [InlineData(HttpStatusCode.BadRequest, false, "[]")]
    [InlineData(HttpStatusCode.BadRequest, true, """{"error":{"details":[{"reason":"API_KEY_INVALID"}]}}""")]
    [InlineData(HttpStatusCode.InternalServerError, false, """{"error":{"details":[{"reason":"API_KEY_INVALID"}]}}""")]
    public void Map_UnrelatedOrUserScopedErrors_DoNotRejectServerKey(HttpStatusCode status, bool userScoped, string json)
    {
        var apiException = CreateApiException(status, "badRequest");
        apiException.Error.Message = "API key not valid.";
        apiException.Error.ErrorResponseContent = json;
        var logger = Substitute.For<ILogger>();
        var budget = new YoutubeQuotaBudget(0, TimeProvider.System);

        Assert.Null(YoutubeApiErrors.Map(apiException, budget, logger, userScoped));
        Assert.Empty(logger.ReceivedCalls());
    }

    private static void AssertServerKeyRejected(GoogleApiException apiException)
    {
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 0, TimeProvider.System);
        using var logs = new CapturingLoggerFactory();
        var logger = logs.CreateLogger(nameof(YoutubeApiErrors));

        var mapped = YoutubeApiErrors.Map(apiException, budget, logger, userScoped: false);

        var userFacing = Assert.IsType<UserFacingException>(mapped);
        Assert.Equal(YoutubeApiErrors.UnavailableMessage, userFacing.Message);
        Assert.DoesNotContain("secret-key", userFacing.ToString());

        var log = Assert.Single(logs.Entries);
        Assert.Equal(LogLevel.Error, log.Level);
        Assert.Contains("rejected the server API key", log.Message);
        Assert.DoesNotContain("secret-key", log.Message);
        Assert.Null(log.Exception);
    }

    [Fact]
    public void Map_InvalidUtf16InRawResponse_UsesKeyMessagePrefix()
    {
        var apiException = CreateApiException(HttpStatusCode.BadRequest, "badRequest");
        apiException.Error.Message = "API key not valid.";
        apiException.Error.ErrorResponseContent = "{\"error\":\"\uD800\"}";

        AssertServerKeyRejected(apiException);
    }

    [Fact]
    public void Map_ServerKeyDetailsWithoutLegacyErrors_LogsOnlyOnce()
    {
        var apiException = CreateApiException(HttpStatusCode.Forbidden, "forbidden");
        apiException.Error.Errors = [];
        apiException.Error.ErrorResponseContent =
            """{"error":{"details":[{"reason":"API_KEY_INVALID"},{"reason":"SERVICE_DISABLED"}]}}""";

        AssertServerKeyRejected(apiException);
    }

    [Fact]
    public void Map_NotFound_ReturnsNull()
    {
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 0, TimeProvider.System);
        var logger = Substitute.For<ILogger>();
        var apiException = CreateApiException(HttpStatusCode.NotFound, "playlistNotFound");

        Assert.Null(YoutubeApiErrors.Map(apiException, budget, logger, userScoped: false));
    }

    [Fact]
    public void RequireApiKey_Empty_ThrowsUserFacingWithoutKeyName()
    {
        var options = new YoutubeApiOptions { ApiKey = "   " };

        var ex = Assert.Throws<UserFacingException>(() => options.RequireApiKey());

        Assert.DoesNotContain(YoutubeApiOptions.SectionName, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(nameof(YoutubeApiOptions.ApiKey), ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static GoogleApiException CreateApiException(HttpStatusCode statusCode, string reason) =>
        new("youtube", $"Error: {reason}")
        {
            HttpStatusCode = statusCode,
            Error = new RequestError
            {
                Code = (int)statusCode,
                Message = reason,
                Errors = [new SingleError { Reason = reason, Message = reason }]
            }
        };
}

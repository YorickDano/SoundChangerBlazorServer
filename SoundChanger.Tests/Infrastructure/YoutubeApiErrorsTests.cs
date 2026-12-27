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
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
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
    public void Map_ServerApiKeyRejected_ReturnsUnavailableAndLogsSingleError(
        HttpStatusCode statusCode,
        string reason)
    {
        var budget = new YoutubeQuotaBudget(dailyBudgetUnits: 0, TimeProvider.System);
        var logger = Substitute.For<ILogger>();
        var apiException = CreateApiException(statusCode, reason);

        var mapped = YoutubeApiErrors.Map(apiException, budget, logger, userScoped: false);

        var userFacing = Assert.IsType<UserFacingException>(mapped);
        Assert.Equal(YoutubeApiErrors.UnavailableMessage, userFacing.Message);

        var errorLogs = logger.ReceivedCalls()
            .Select(call => call.GetArguments())
            .Where(args => args.Length == 5 && args[0] is LogLevel.Error)
            .ToList();
        Assert.Single(errorLogs);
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

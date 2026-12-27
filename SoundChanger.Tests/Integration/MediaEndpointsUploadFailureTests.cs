using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Services;
using SoundChanger.Tests.Testing.Attributes;
using SoundChangerBlazorServer.Endpoints;

namespace SoundChanger.Tests.Integration;

[TestCategory(TestCategory.Unit)]
public class MediaEndpointsUploadFailureTests
{
    [Fact]
    public void MapUploadFailure_IoException_Returns500WithCorrelationRef()
    {
        var context = new DefaultHttpContext();
        var result = MediaEndpoints.MapUploadFailure(
            new IOException("disk full"),
            context,
            NullLogger.Instance,
            "song.mp3");

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, status.StatusCode);

        var valueResult = Assert.IsAssignableFrom<IValueHttpResult>(result);
        var json = JsonSerializer.Serialize(valueResult.Value);
        Assert.Contains("ref:", json, StringComparison.Ordinal);
    }

    [Fact]
    public void MapUploadFailure_BadHttpRequestException_PreservesStatusCode()
    {
        var context = new DefaultHttpContext();
        var result = MediaEndpoints.MapUploadFailure(
            new BadHttpRequestException("payload too large", StatusCodes.Status413PayloadTooLarge),
            context,
            NullLogger.Instance,
            "song.mp3");

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
    }

    [Fact]
    public void MapUploadFailure_ServerBusy_Returns503WithRetryAfter()
    {
        var context = new DefaultHttpContext();
        var result = MediaEndpoints.MapUploadFailure(
            UserFacingException.ServerBusy(),
            context,
            NullLogger.Instance,
            "song.mp3");

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status.StatusCode);
        Assert.Equal("5", context.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public void MapUploadFailure_ProcessingTimedOut_Returns504()
    {
        var context = new DefaultHttpContext();
        var result = MediaEndpoints.MapUploadFailure(
            UserFacingException.ProcessingTimedOut(TimeSpan.FromSeconds(30)),
            context,
            NullLogger.Instance,
            "song.mp3");

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status504GatewayTimeout, status.StatusCode);
    }

    [Fact]
    public void MapUploadFailure_UploadTooLarge_Returns413()
    {
        var context = new DefaultHttpContext();
        var result = MediaEndpoints.MapUploadFailure(
            UserFacingException.UploadTooLarge(1024 * 1024),
            context,
            NullLogger.Instance,
            "song.mp3");

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, status.StatusCode);
    }

    [Fact]
    public void MapUploadFailure_UnreadableAudio_Returns422()
    {
        var context = new DefaultHttpContext();
        var result = MediaEndpoints.MapUploadFailure(
            UserFacingException.UnreadableAudio(),
            context,
            NullLogger.Instance,
            "song.mp3");

        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, status.StatusCode);
    }
}

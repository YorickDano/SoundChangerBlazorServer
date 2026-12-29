using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Audio;
using SoundChanger.Tests.Testing.Http;

namespace SoundChanger.Tests.Infrastructure;

[TestCategory(TestCategory.Unit)]
public class YoutubeThumbnailFetcherTests
{
    [Theory]
    [InlineData("https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg")]
    [InlineData("https://i9.ytimg.com/vi_webp/dQw4w9WgXcQ/maxresdefault.webp")]
    [InlineData("https://yt3.ggpht.com/ytc/AIdro_test=s800-c-k-c0x00ffffff-no-rj")]
    [InlineData("https://lh3.googleusercontent.com/some-art=w544-h544")]
    [InlineData("https://I.YTIMG.COM./vi/test/default.jpg")]
    public void TryValidateUrl_AllowsTrustedHttpsThumbnailHosts(string url)
    {
        Assert.True(YoutubeThumbnailFetcher.TryValidateUrl(url, out var uri));
        Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://i.ytimg.com/vi/abc/hqdefault.jpg")]
    [InlineData("https://i.ytimg.com:8443/vi/abc/hqdefault.jpg")]
    [InlineData("https://user:pass@i.ytimg.com/vi/abc/hqdefault.jpg")]
    [InlineData("https://ytimg.com/vi/abc/hqdefault.jpg")]
    [InlineData("https://evil-ytimg.com/vi/abc/hqdefault.jpg")]
    [InlineData("https://i.ytimg.com.evil.com/vi/abc/hqdefault.jpg")]
    [InlineData("https://127.0.0.1/image.jpg")]
    [InlineData("https://[::1]/image.jpg")]
    [InlineData("file:///etc/passwd")]
    public void TryValidateUrl_RejectsUntrustedOrNonHttpsUrls(string? url)
    {
        Assert.False(YoutubeThumbnailFetcher.TryValidateUrl(url, out _));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "image/jpeg")]
    [InlineData(HttpStatusCode.Found, "image/jpeg")]
    [InlineData(HttpStatusCode.OK, "text/html")]
    public async Task TryFetchAsync_RejectsNonSuccessRedirectsAndNonImages(HttpStatusCode status, string contentType)
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(status)
        {
            Content = new ByteArrayContent([1, 2, 3])
            {
                Headers = { ContentType = new MediaTypeHeaderValue(contentType) }
            }
        });
        using var client = new HttpClient(handler);
        var fetcher = new YoutubeThumbnailFetcher(client, NullLogger<YoutubeThumbnailFetcher>.Instance);

        var cover = await fetcher.TryFetchAsync(
            "https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg",
            TestContext.Current.CancellationToken);

        Assert.Null(cover);
    }

    [Fact]
    public async Task TryFetchAsync_RejectsContentLengthAndStreamExceeding2MiB()
    {
        var oversized = new byte[YoutubeThumbnailFetcher.MaxDownloadBytes + 64];

        // 1. Declared Content-Length > 2 MiB
        var declaredHandler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(oversized)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("image/jpeg") }
            }
        });
        using var declaredClient = new HttpClient(declaredHandler);
        var declaredFetcher = new YoutubeThumbnailFetcher(declaredClient, NullLogger<YoutubeThumbnailFetcher>.Instance);
        Assert.Null(await declaredFetcher.TryFetchAsync(
            "https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg",
            TestContext.Current.CancellationToken));

        // 2. Chunked / no Content-Length stream > 2 MiB
        var streamHandler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(oversized))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("image/jpeg") }
            }
        });
        using var streamClient = new HttpClient(streamHandler);
        var streamFetcher = new YoutubeThumbnailFetcher(streamClient, NullLogger<YoutubeThumbnailFetcher>.Instance);
        Assert.Null(await streamFetcher.TryFetchAsync(
            "https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg",
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TryFetchAsync_NeverCallsHttpClientForDisallowedHost()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(handler);
        var fetcher = new YoutubeThumbnailFetcher(client, NullLogger<YoutubeThumbnailFetcher>.Instance);

        var cover = await fetcher.TryFetchAsync("https://example.com/cover.jpg", TestContext.Current.CancellationToken);

        Assert.Null(cover);
        Assert.Empty(handler.RecordedRequests);
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    [RequiresFfmpeg]
    public async Task TryFetchAsync_SanitizesValidThumbnailImageIntoJpegCoverArt(string kind)
    {
        FfmpegTestHelpers.SkipIfMissing();
        var ct = TestContext.Current.CancellationToken;
        var (imageBytes, contentType, url) = kind == "png"
            ? (FfmpegTestHelpers.CreateZeroPng(640, 480), "image/png", "https://i.ytimg.com/vi/test/hqdefault.png")
            : (await CreateRealisticJpegBytesAsync(ct), "image/jpeg", "https://i.ytimg.com/vi/test/mqdefault.jpg");

        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(imageBytes)
            {
                Headers = { ContentType = new MediaTypeHeaderValue(contentType) }
            }
        });
        using var client = new HttpClient(handler);
        var fetcher = new YoutubeThumbnailFetcher(client, NullLogger<YoutubeThumbnailFetcher>.Instance);

        var cover = await fetcher.TryFetchAsync(url, ct);

        Assert.NotNull(cover);
        var span = cover.Jpeg.Span;
        Assert.True(span.Length >= 3);
        Assert.Equal(0xFF, span[0]);
        Assert.Equal(0xD8, span[1]);
        Assert.Equal(0xFF, span[2]);
    }

    private static async Task<byte[]> CreateRealisticJpegBytesAsync(CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sc-test-thumb-{Guid.NewGuid():N}.jpg");
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = FFMpegCore.GlobalFFOptions.GetFFMpegBinaryPath(FFMpegCore.GlobalFFOptions.Current),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[]
            {
                "-hide_banner", "-v", "error", "-y",
                "-f", "lavfi", "-i", "testsrc=s=320x180:d=1",
                "-frames:v", "1", "-c:v", "mjpeg", "-q:v", "4", path
            })
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = System.Diagnostics.Process.Start(startInfo)!;
            await process.WaitForExitAsync(ct);
            Assert.Equal(0, process.ExitCode);
            return await File.ReadAllBytesAsync(path, ct);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}

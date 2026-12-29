using System.Buffers;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Audio;
using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Safely downloads YouTube thumbnails over HTTPS from an explicit host allowlist into a
/// bounded local temp file, then re-encodes via <see cref="CoverArtExtractor"/> so remote
/// URLs are never passed to FFmpeg and untrusted image bytes never reach exported files raw.
/// </summary>
public sealed class YoutubeThumbnailFetcher
{
    public const string HttpClientName = "YoutubeThumbnail";
    internal const int MaxDownloadBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly string[] AllowedHostSuffixes =
    [
        ".ytimg.com",
        ".ggpht.com",
        ".googleusercontent.com"
    ];

    private readonly Func<HttpClient> _createClient;
    private readonly ILogger<YoutubeThumbnailFetcher> _logger;

    public YoutubeThumbnailFetcher(
        IHttpClientFactory httpClientFactory,
        ILogger<YoutubeThumbnailFetcher> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _createClient = () => httpClientFactory.CreateClient(HttpClientName);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal YoutubeThumbnailFetcher(HttpClient httpClient, ILogger<YoutubeThumbnailFetcher> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _createClient = () => httpClient;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static bool TryValidateUrl(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed)
            || !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !parsed.IsDefaultPort
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || parsed.HostNameType != UriHostNameType.Dns)
        {
            return false;
        }

        var host = parsed.IdnHost.TrimEnd('.');
        if (!IsAllowedHost(host))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    public async Task<CoverArt?> TryFetchAsync(string? thumbnailUrl, CancellationToken cancellationToken = default)
    {
        if (!TryValidateUrl(thumbnailUrl, out var uri))
        {
            return null;
        }

        string? tempPath = null;
        try
        {
            // Scope the short timeout to HTTP download only; CoverArtExtractor enforces its own local timeouts.
            using (var downloadTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                downloadTimeoutCts.CancelAfter(RequestTimeout);
                var downloadToken = downloadTimeoutCts.Token;

                var client = _createClient();
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, downloadToken)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                if (response.Content.Headers.ContentLength is > MaxDownloadBytes)
                {
                    return null;
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrEmpty(mediaType)
                    && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                tempPath = Path.Combine(Path.GetTempPath(), $"sc-yt-thumb-{Guid.NewGuid():N}.img");
                if (!await WriteBoundedAsync(response.Content, tempPath, downloadToken).ConfigureAwait(false))
                {
                    return null;
                }
            }

            return await CoverArtExtractor.TryExtractFromImageAsync(tempPath, cancellationToken, _logger)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Skipped YouTube thumbnail ({ExceptionType}).", ex.GetType().Name);
            return null;
        }
        finally
        {
            if (tempPath is not null)
            {
                StorageFileHelper.TryDeleteFile(tempPath);
            }
        }
    }

    private static bool IsAllowedHost(string host)
    {
        foreach (var suffix in AllowedHostSuffixes)
        {
            // Require a non-empty subdomain before the suffix (matches *.ytimg.com etc.).
            if (host.Length > suffix.Length
                && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> WriteBoundedAsync(
        HttpContent content,
        string destinationPath,
        CancellationToken ct)
    {
        await using var source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dest = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 16 * 1024,
            useAsync: true);

        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        long total = 0;
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > MaxDownloadBytes)
                {
                    return false;
                }

                await dest.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return total > 0;
    }
}

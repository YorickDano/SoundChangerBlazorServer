using System.Globalization;
using SoundChanger.Core.Jobs;

namespace SoundChanger.Infrastructure.YouTube;

/// <summary>
/// Parses machine-formatted progress lines emitted by yt-dlp via
/// <c>--progress-template</c> (<c>SC_DL:</c> and <c>SC_PP:</c> prefixes).
/// </summary>
internal static class YtDlpProgressParser
{
    public const string DownloadPrefix = "SC_DL:";
    public const string PostProcessPrefix = "SC_PP:";

    public const string DownloadTemplate =
        "download:" + DownloadPrefix +
        "%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.eta)s";

    public const string PostProcessTemplate =
        "postprocess:" + PostProcessPrefix + "%(progress.status)s";

    private const double DownloadPhaseWeight = 90.0;
    private const double PostProcessPercent = 92.0;
    private const double MaxEtaSeconds = 3600.0;

    public static bool IsProgressLine(ReadOnlySpan<char> line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith(DownloadPrefix, StringComparison.Ordinal)
            || trimmed.StartsWith(PostProcessPrefix, StringComparison.Ordinal);
    }

    public static bool TryParse(ReadOnlySpan<char> rawLine, out AudioJobProgress progress)
    {
        var line = rawLine.Trim();

        if (line.StartsWith(DownloadPrefix, StringComparison.Ordinal))
        {
            return TryParseDownload(line[DownloadPrefix.Length..], out progress);
        }

        if (line.StartsWith(PostProcessPrefix, StringComparison.Ordinal))
        {
            var status = line[PostProcessPrefix.Length..].Trim();
            if (status.Equals("finished", StringComparison.OrdinalIgnoreCase))
            {
                progress = new AudioJobProgress(99.0, null, AudioJobStages.Finalizing);
                return true;
            }

            progress = new AudioJobProgress(PostProcessPercent, null, AudioJobStages.ConvertingToMp3);
            return true;
        }

        progress = default;
        return false;
    }

    private static bool TryParseDownload(ReadOnlySpan<char> payload, out AudioJobProgress progress)
    {
        Span<Range> parts = stackalloc Range[5];
        var count = payload.Split(parts, '|');
        if (count < 4)
        {
            progress = default;
            return false;
        }

        var downloaded = TryParseDouble(payload[parts[0]]);
        var total = TryParseDouble(payload[parts[1]]) ?? TryParseDouble(payload[parts[2]]);
        var etaSeconds = TryParseDouble(payload[parts[3]]);

        double? percent = null;
        if (downloaded is >= 0 && total is > 0)
        {
            var ratio = Math.Clamp(downloaded.Value / total.Value, 0.0, 1.0);
            percent = ratio * DownloadPhaseWeight;
        }

        TimeSpan? eta = null;
        if (etaSeconds is >= 0)
        {
            eta = TimeSpan.FromSeconds(Math.Min(etaSeconds.Value, MaxEtaSeconds));
        }

        progress = new AudioJobProgress(percent, eta, AudioJobStages.Downloading);
        return true;
    }

    private static double? TryParseDouble(ReadOnlySpan<char> value)
    {
        var trimmed = value.Trim();
        if (trimmed.IsEmpty
            || trimmed.Equals("NA", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed)
            ? parsed
            : null;
    }
}

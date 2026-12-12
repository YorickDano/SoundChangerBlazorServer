using System.Globalization;

namespace SoundChanger.Core.Services;

/// <summary>
/// An expected, user-caused rejection whose <see cref="UserMessage"/> is
/// safe and meant to be shown in the UI as-is (limits, quotas, timeouts, busy server).
/// </summary>
public class UserFacingException : InvalidOperationException
{
    public UserFacingException(string message)
        : base(message)
    {
    }

    public UserFacingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public string UserMessage => Message;
}

/// <summary>A workspace quota, file size, timeout, or duration limit was exceeded.</summary>
public sealed class AudioLimitExceededException : UserFacingException
{
    public AudioLimitExceededException(string message)
        : base(message)
    {
    }

    public static AudioLimitExceededException Quota(long usedBytes, long quotaBytes) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"Workspace storage limit reached ({ToMegabytes(usedBytes):F0} of {ToMegabytes(quotaBytes):F0} MB). Delete some versions or cuts and try again."));

    public static AudioLimitExceededException GlobalStorageFull() =>
        new("The server's temporary audio storage is full right now. Please try again in a few minutes.");

    public static AudioLimitExceededException TrackTooLong(TimeSpan duration, TimeSpan limit) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"This track is {Math.Ceiling(duration.TotalMinutes):F0} min long; tracks up to {limit.TotalMinutes:0.#} min are supported."));

    public static AudioLimitExceededException OutputTooLong(TimeSpan duration, TimeSpan limit) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"The result would be {Math.Ceiling(duration.TotalMinutes):F0} min long; outputs up to {limit.TotalMinutes:0.#} min are supported. Use a higher tempo or a shorter track."));

    public static AudioLimitExceededException UploadTooLarge(long limitBytes) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"Files larger than {ToMegabytes(limitBytes):F0} MB are not supported."));

    public static AudioLimitExceededException WavTooLarge(long maxSafeBytes) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"The WAV output would exceed the {maxSafeBytes / 1024.0 / 1024.0 / 1024.0:0.0} GB WAV format limit. Export as MP3 or use a shorter duration / higher tempo."));

    public static AudioLimitExceededException DownloadTimedOut(TimeSpan timeout) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"YouTube download timed out after {FormatTimeout(timeout)}. Please try again."));

    public static AudioLimitExceededException ProcessingTimedOut(TimeSpan timeout) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"Audio processing timed out after {FormatTimeout(timeout)}. Try a shorter track or simpler export settings."));

    public static AudioLimitExceededException UnreadableAudio() =>
        new("Could not read this audio file. Make sure it is a valid, uncorrupted audio track.");

    private static double ToMegabytes(long bytes) => bytes / 1024.0 / 1024.0;

    private static string FormatTimeout(TimeSpan timeout) =>
        timeout.TotalMinutes >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{timeout.TotalMinutes:0.#} min")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds))} s");
}

/// <summary>The job queue refused a new audio job (workspace or server busy).</summary>
public sealed class AudioJobRejectedException : UserFacingException
{
    public const string WorkspaceBusyMessage =
        "Another audio operation is already running in your workspace. Wait for it to finish and try again.";

    public const string ServerBusyMessage =
        "The server is busy processing other audio right now. Please try again in a minute.";

    public AudioJobRejectedException(string message)
        : base(message)
    {
    }
}

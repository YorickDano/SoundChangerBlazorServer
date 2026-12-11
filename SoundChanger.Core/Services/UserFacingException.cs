using System.Globalization;

namespace SoundChanger.Core.Services;

/// <summary>
/// An expected, user-caused rejection whose <see cref="Exception.Message"/> is
/// safe and meant to be shown in the UI as-is (limits, quotas, busy server).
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
}

/// <summary>A workspace quota, file size, or duration limit was exceeded.</summary>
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

    public static AudioLimitExceededException UnreadableAudio() =>
        new("Could not read this audio file. Make sure it is a valid, uncorrupted audio track.");

    private static double ToMegabytes(long bytes) => bytes / 1024.0 / 1024.0;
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

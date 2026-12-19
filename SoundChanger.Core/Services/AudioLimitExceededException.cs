using System.Globalization;

namespace SoundChanger.Core.Services;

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

    public static AudioLimitExceededException TooManyGuestWorkspaces() =>
        new("Too many temporary guest sessions are active right now. Close unused tabs, sign in with Google, or try again shortly.");

    public static AudioLimitExceededException TooManyGuestCircuits() =>
        new("Too many open tabs from this connection. Close an existing tab or sign in with Google to continue.");

    public static AudioLimitExceededException WorkspaceExpired() =>
        new("Your temporary guest session has expired. Refresh the page or sign in with Google to start a new session.");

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

    private static double ToMegabytes(long bytes) => bytes / 1024.0 / 1024.0;

    private static string FormatTimeout(TimeSpan timeout) =>
        timeout.TotalMinutes >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{timeout.TotalMinutes:0.#} min")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds))} s");
}

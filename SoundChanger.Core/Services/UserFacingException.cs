using System.Globalization;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Services;

/// <summary>
/// An expected, user-caused rejection whose <see cref="Exception.Message"/> is
/// safe and meant to be shown in the UI as-is (limits, quotas, timeouts, busy server,
/// rate limits, sign-in gates, invalid audio).
/// </summary>
public class UserFacingException : Exception
{
    public const string WorkspaceBusyMessage =
        "Another audio operation is already running in your workspace. Wait for it to finish and try again.";

    public const string ServerBusyMessage =
        "The server is busy processing other audio right now. Please try again in a minute.";

    public UserFacingException(string message)
        : base(message)
    {
    }

    public UserFacingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public int StatusCode { get; init; } = 422;

    public TimeSpan? RetryAfter { get; init; }

    public bool IsWorkspaceBusy { get; init; }

    public bool IsRetryableCapacity { get; init; }

    public static UserFacingException UnreadableAudio(Exception? cause = null) =>
        cause is null
            ? new("Could not read this audio file. Make sure it is a valid, uncorrupted audio track.")
            : new("Could not read this audio file. Make sure it is a valid, uncorrupted audio track.", cause);

    public static UserFacingException Quota(long usedBytes, long quotaBytes) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"Workspace storage limit reached ({ByteSize.ToMegabytes(usedBytes):F0} of {ByteSize.ToMegabytes(quotaBytes):F0} MB). Delete some versions or cuts and try again."));

    public static UserFacingException GlobalStorageFull() =>
        new("The server's temporary audio storage is full right now. Please try again in a few minutes.");

    public static UserFacingException TooManyGuestWorkspaces() =>
        new("Too many temporary guest sessions are active right now. Close unused tabs, sign in with Google, or try again shortly.");

    public static UserFacingException TooManyCircuits() =>
        new("Too many open tabs for this account. Close an existing tab to continue.");

    public static UserFacingException TooManyJobsFromNetwork() =>
        new("Too many audio jobs are running from your network. Wait for one to finish or sign in with Google.")
        { IsRetryableCapacity = true };

    public static UserFacingException TooManyGuestCircuits() =>
        new("Too many open tabs from this connection. Close an existing tab or sign in with Google to continue.");

    public static UserFacingException WorkspaceExpired() =>
        new("Your temporary guest session has expired. Refresh the page or sign in with Google to start a new session.");

    public static UserFacingException WorkspaceMoving() =>
        new("Your files are being moved to your Google account. Reload the page in a few seconds.");

    public static UserFacingException TrackTooLong(TimeSpan duration, TimeSpan limit) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"This track is {Math.Ceiling(duration.TotalMinutes):F0} min long; tracks up to {limit.TotalMinutes:0.#} min are supported."));

    public static UserFacingException OutputTooLong(TimeSpan duration, TimeSpan limit) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"The result would be {Math.Ceiling(duration.TotalMinutes):F0} min long; outputs up to {limit.TotalMinutes:0.#} min are supported. Use a higher tempo or a shorter track."));

    public static UserFacingException UploadTooLarge(long limitBytes) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"Files larger than {ByteSize.ToMegabytes(limitBytes):F0} MB are not supported."))
        {
            StatusCode = 413
        };

    public static UserFacingException WavTooLarge(long maxSafeBytes) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"The WAV output would exceed the {maxSafeBytes / 1024.0 / 1024.0 / 1024.0:0.0} GB WAV format limit. Export as MP3 or use a shorter duration / higher tempo."));

    public static UserFacingException DownloadTimedOut(TimeSpan timeout) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"YouTube download timed out after {FormatTimeout(timeout)}. Please try again."))
        {
            StatusCode = 504
        };

    public static UserFacingException ProcessingTimedOut(TimeSpan timeout) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"Audio processing timed out after {FormatTimeout(timeout)}. Try a shorter track or simpler export settings."))
        {
            StatusCode = 504
        };

    public static UserFacingException WorkspaceBusy() => new(WorkspaceBusyMessage) { IsWorkspaceBusy = true };

    public static UserFacingException ServerBusy(bool retryableCapacity = true) =>
        new(ServerBusyMessage) { StatusCode = 503, IsRetryableCapacity = retryableCapacity };

    public static UserFacingException RateLimited(TimeSpan? retryAfter) =>
        new(BuildRateLimitMessage(retryAfter)) { StatusCode = 429, RetryAfter = retryAfter };

    public static UserFacingException TrackInUse() =>
        new("This track is currently in use by an active audio operation. Wait for it to finish before deleting.");

    public static UserFacingException WorkspaceQueueFull(int limit) =>
        new(string.Create(
            CultureInfo.InvariantCulture,
            $"You already have {limit} jobs queued in this lane. Wait for one to finish or cancel one before adding more."));

    public static UserFacingException SourceTrackDeleted() =>
        new("The source track was removed before processing started.");

    private static string FormatTimeout(TimeSpan timeout) =>
        timeout.TotalMinutes >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{timeout.TotalMinutes:0.#} min")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds))} s");

    private static string BuildRateLimitMessage(TimeSpan? retryAfter)
    {
        if (retryAfter is not { } wait || wait <= TimeSpan.Zero)
        {
            return "Too many requests. Please wait a little and try again.";
        }

        var seconds = (int)Math.Ceiling(wait.TotalSeconds);
        if (seconds >= 120)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Too many requests. Please try again in {Math.Ceiling(seconds / 60.0):F0} minutes.");
        }

        return seconds == 1
            ? "Too many requests. Please try again in 1 second."
            : string.Create(CultureInfo.InvariantCulture, $"Too many requests. Please try again in {seconds} seconds.");
    }
}

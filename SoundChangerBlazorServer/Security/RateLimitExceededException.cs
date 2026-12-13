using System.Globalization;
using SoundChanger.Core.Services;

namespace SoundChangerBlazorServer.Security;

public sealed class RateLimitExceededException : UserFacingException
{
    public RateLimitExceededException(TimeSpan? retryAfter)
        : base(BuildMessage(retryAfter))
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }

    private static string BuildMessage(TimeSpan? retryAfter)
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

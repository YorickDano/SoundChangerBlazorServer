namespace SoundChanger.Core.Services;

/// <summary>
/// An expected, user-caused rejection whose <see cref="UserMessage"/> is
/// safe and meant to be shown in the UI as-is (limits, quotas, timeouts, busy server, invalid audio).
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

    public static UserFacingException UnreadableAudio() =>
        new("Could not read this audio file. Make sure it is a valid, uncorrupted audio track.");
}

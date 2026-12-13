namespace SoundChanger.Core.Services;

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

    public static AudioJobRejectedException WorkspaceBusy() => new(WorkspaceBusyMessage);

    public static AudioJobRejectedException ServerBusy() => new(ServerBusyMessage);
}

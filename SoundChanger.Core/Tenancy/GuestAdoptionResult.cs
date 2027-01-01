namespace SoundChanger.Core.Tenancy;

public enum GuestAdoptionStatus
{
    NothingToAdopt,
    Completed,
    Deferred,
    Failed
}

/// <summary>
/// Summary of a guest-to-user workspace adoption during sign-in.
/// </summary>
public sealed record GuestAdoptionResult(
    GuestAdoptionStatus Status,
    int FilesMoved = 0,
    int FilesDroppedForQuota = 0,
    long BytesDroppedForQuota = 0,
    int FilesFailed = 0,
    int JobsCancelled = 0)
{
    public static GuestAdoptionResult Nothing { get; } = new(GuestAdoptionStatus.NothingToAdopt);

    public bool HasDataLoss => FilesDroppedForQuota > 0 || FilesFailed > 0;

    public bool RequiresAttention =>
        Status is GuestAdoptionStatus.Deferred or GuestAdoptionStatus.Failed || HasDataLoss || JobsCancelled > 0;

    internal Action? NotifyMovedCallback { get; init; }

    /// <summary>
    /// Notifies any remaining guest tabs that their workspace was adopted so they can
    /// reload cleanly after the sign-in response has written the new auth cookie.
    /// </summary>
    public void NotifyMoved() => NotifyMovedCallback?.Invoke();
}

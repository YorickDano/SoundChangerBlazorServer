namespace SoundChanger.Core.Tenancy;

/// <summary>
/// Summary of a guest-to-user workspace adoption during sign-in.
/// </summary>
public readonly record struct GuestAdoptionResult(
    int FilesMoved,
    int FilesDroppedForQuota,
    long BytesDroppedForQuota)
{
    private readonly Action? _notifyMoved;

    internal GuestAdoptionResult(
        int filesMoved,
        int filesDroppedForQuota,
        long bytesDroppedForQuota,
        Action? notifyMoved)
        : this(filesMoved, filesDroppedForQuota, bytesDroppedForQuota)
    {
        _notifyMoved = notifyMoved;
    }

    /// <summary>
    /// Notifies any remaining guest tabs that their workspace was adopted so they can
    /// reload cleanly after the sign-in response has written the new auth cookie.
    /// </summary>
    public void NotifyMoved() => _notifyMoved?.Invoke();

    public bool Equals(GuestAdoptionResult other) =>
        FilesMoved == other.FilesMoved
        && FilesDroppedForQuota == other.FilesDroppedForQuota
        && BytesDroppedForQuota == other.BytesDroppedForQuota;

    public override int GetHashCode() =>
        HashCode.Combine(FilesMoved, FilesDroppedForQuota, BytesDroppedForQuota);
}

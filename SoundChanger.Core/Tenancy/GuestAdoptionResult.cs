namespace SoundChanger.Core.Tenancy;

/// <summary>
/// Summary of a guest-to-user workspace adoption during sign-in.
/// </summary>
public readonly record struct GuestAdoptionResult(
    int FilesMoved,
    int FilesDroppedForQuota,
    long BytesDroppedForQuota);

namespace SoundChanger.Core.Tenancy;

internal static class WorkspaceAccounting
{
    internal static bool IsDrifted(long disk, long accounted) =>
        disk - accounted > Math.Max(accounted / 20, 16L << 20);
}

namespace SoundChanger.Core.Utils;

/// <summary>
/// Shared binary megabyte (MiB) conversion helpers used by options, quotas, and UI formatting.
/// </summary>
public static class ByteSize
{
    public const long BytesPerMegabyte = 1024L * 1024L;

    public static double ToMegabytes(long bytes) => bytes / (double)BytesPerMegabyte;

    public static long FromMegabytes(double megabytes, double maxMegabytes = double.PositiveInfinity)
    {
        if (!double.IsFinite(megabytes) || megabytes <= 0)
        {
            return 0;
        }

        var clamped = Math.Min(megabytes, maxMegabytes);
        return (long)(clamped * BytesPerMegabyte);
    }
}

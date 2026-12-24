using System.Security.Cryptography;

namespace SoundChanger.Core.Models;

/// <summary>A re-encoded JPEG thumbnail shared across versions of a track.</summary>
public sealed class CoverArt(ReadOnlySpan<byte> jpeg)
{
    public const int WorkspaceBudget = 4 * 1024 * 1024;

    public string Id { get; } = Convert.ToHexStringLower(SHA256.HashData(jpeg).AsSpan(0, 16));
    public ReadOnlyMemory<byte> Jpeg { get; } = jpeg.ToArray();

    internal static int RemainingBudget(IEnumerable<AudioFile> tracks) =>
        WorkspaceBudget - tracks.Select(t => t.Cover).OfType<CoverArt>().Distinct().Sum(c => c.Jpeg.Length);
}

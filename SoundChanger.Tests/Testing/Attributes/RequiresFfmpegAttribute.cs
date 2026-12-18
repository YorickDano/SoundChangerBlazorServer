using Xunit.v3;

namespace SoundChanger.Tests.Testing.Attributes;

/// <summary>
/// Marks tests that require <c>ffmpeg</c> and <c>ffprobe</c> on PATH.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequiresFfmpegAttribute : Attribute, ITraitAttribute
{
    public IReadOnlyCollection<KeyValuePair<string, string>> GetTraits() =>
        [new KeyValuePair<string, string>("RequiresFfmpeg", "true")];
}

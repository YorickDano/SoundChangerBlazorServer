using System.Runtime.CompilerServices;

namespace SoundChanger.Tests.Testing.Attributes;

public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = "ffmpeg/ffprobe are not available on PATH.";
        SkipType = typeof(FfmpegAvailability);
        SkipUnless = nameof(FfmpegAvailability.IsAvailable);
    }
}

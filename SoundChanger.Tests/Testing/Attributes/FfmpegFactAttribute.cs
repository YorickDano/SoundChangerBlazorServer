using System.Runtime.CompilerServices;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Testing.Attributes;

public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = "ffmpeg/ffprobe are not available on PATH.";
        SkipType = typeof(FfmpegAvailability);
        SkipUnless = nameof(FfmpegAvailability.IsAvailable);
    }
}

public static class FfmpegAvailability
{
    private static readonly Lazy<bool> s_available = new(() => Probe("ffmpeg") && Probe("ffprobe"));

    private static bool Probe(string tool) => ExternalToolsStartupCheck
        .ProbeExecutableAsync(tool, "-version", TimeSpan.FromSeconds(5), CancellationToken.None)
        .GetAwaiter()
        .GetResult();

    public static bool IsAvailable => s_available.Value;
}

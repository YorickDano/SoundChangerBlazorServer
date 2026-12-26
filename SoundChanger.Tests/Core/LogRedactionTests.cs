using SoundChanger.Core.Utils;
using SoundChanger.Tests.Testing.Attributes;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class LogRedactionTests
{
    [Fact]
    public void ScrubPaths_RemovesFullPathDirectoryAndFileName()
    {
        var dir = Path.Combine(Path.GetTempPath(), "private-key");
        var path = Path.Combine(dir, "private-song.mp3");
        var summary = $"<file {LogRedaction.Summarize("private-song.mp3")}>";
        Assert.Equal($"{summary} <dir> {summary}",
            LogRedaction.ScrubPaths($"{path} {dir} private-song.mp3", path));
    }

    [Fact]
    public void ScrubPaths_HandlesSharedDirectoryAndFfmpegSeparators()
    {
        var input = Path.Combine("workspace-key", "private.wav");
        var output = Path.Combine("workspace-key", "private.mp3");
        var text = $"{input} -> {output}".Replace('\\', '/');
        var result = LogRedaction.ScrubPaths(text, input, output);
        Assert.DoesNotContain("workspace-key", result, StringComparison.Ordinal);
        Assert.DoesNotContain("private", result, StringComparison.Ordinal);
    }

    [Fact]
    public void ScrubPaths_SkipsNullPaths()
    {
        Assert.Equal("unchanged", LogRedaction.ScrubPaths("unchanged", null, "", " "));
        Assert.Empty(LogRedaction.ScrubPaths(null));
    }

    [Fact]
    public void SanitizeExternalOutput_StripsAnsiAndControlChars() =>
        Assert.Equal("ERR  x", LogRedaction.SanitizeExternalOutput("\u001b[31mERR\u001b[0m\r\nx"));

    [Fact]
    public void SanitizeExternalOutput_TruncatesWithEllipsis()
    {
        Assert.Equal("abc…", LogRedaction.SanitizeExternalOutput("abcdef", 4));
        Assert.Equal("abcd", LogRedaction.SanitizeExternalOutput("abcd", 4));
        Assert.Empty(LogRedaction.SanitizeExternalOutput("abc", 0));
    }

    [Fact]
    public void DescribeException_UsesTypeAndScrubbedMessage()
    {
        var file = Path.Combine("private", "song.wav");
        var error = new IOException($"failed:\n{file}");
        Assert.Equal($"IOException: failed: <file {LogRedaction.Summarize("song.wav")}>",
            LogRedaction.DescribeException(error, file));
    }
}

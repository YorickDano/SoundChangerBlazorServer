using SoundChanger.Core.Options;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Core;

[TestCategory(TestCategory.Unit)]
public class ExternalToolsOptionsTests
{
    [Fact]
    public void Resolve_EmptyValues_ReturnsNullsForPathResolution()
    {
        using var dir = new TestDirectory();
        var resolved = new ExternalToolsOptions().Resolve(dir.RootPath);

        Assert.Null(resolved.BinaryFolder);
        Assert.Null(resolved.YtDlpPath);
        Assert.Null(resolved.FFmpegPath);
        Assert.Null(resolved.GetFFmpegBinaryFolder());
        Assert.Equal("yt-dlp", resolved.ResolveYtDlpPath("yt-dlp"));
        Assert.Equal("ffmpeg", resolved.ResolveFFmpegPath("ffmpeg"));
    }

    [Fact]
    public void Resolve_RelativeBinaryFolder_ResolvesAgainstContentRoot()
    {
        using var dir = new TestDirectory();
        var resolved = new ExternalToolsOptions
        {
            BinaryFolder = "custom-bin"
        }.Resolve(dir.RootPath);

        var expectedFolder = Path.GetFullPath("custom-bin", dir.RootPath);
        Assert.Equal(expectedFolder, resolved.BinaryFolder);
        Assert.Equal(expectedFolder, resolved.GetFFmpegBinaryFolder());
        Assert.Equal(Path.Combine(expectedFolder, "yt-dlp"), resolved.ResolveYtDlpPath("yt-dlp"));
        Assert.Equal(Path.Combine(expectedFolder, "ffmpeg"), resolved.ResolveFFmpegPath("ffmpeg"));
    }

    [Fact]
    public void Resolve_BareCommandNames_PreservedAndOverrideBinaryFolder()
    {
        using var dir = new TestDirectory();
        var resolved = new ExternalToolsOptions
        {
            BinaryFolder = "custom-bin",
            YtDlpPath = "yt-dlp",
            FFmpegPath = "ffmpeg"
        }.Resolve(dir.RootPath);

        Assert.Equal("yt-dlp", resolved.YtDlpPath);
        Assert.Equal("ffmpeg", resolved.FFmpegPath);
        // Bare command override must bypass BinaryFolder so FFMpegCore also resolves from PATH.
        Assert.Null(resolved.GetFFmpegBinaryFolder());
        Assert.Equal("yt-dlp", resolved.ResolveYtDlpPath("yt-dlp.exe"));
        Assert.Equal("ffmpeg", resolved.ResolveFFmpegPath("ffmpeg.exe"));
    }

    [Fact]
    public void GetFFmpegBinaryFolder_PrefersExplicitFFmpegPathOverBinaryFolder()
    {
        using var dir = new TestDirectory();
        var binDir = dir.GetFilePath("bin-a");
        var explicitDir = dir.SubDirectory("bin-b");

        var resolved = new ExternalToolsOptions
        {
            BinaryFolder = binDir,
            FFmpegPath = Path.Combine(explicitDir, "ffmpeg")
        }.Resolve(dir.RootPath);

        Assert.Equal(explicitDir, resolved.GetFFmpegBinaryFolder());
    }

    [Fact]
    public void StartupCheck_FindsToolsInConfiguredFolderOrPath()
    {
        using var dir = new TestDirectory();
        var windowsBinDir = dir.SubDirectory("win-bin");
        var unixBinDir = dir.SubDirectory("unix-bin");

        dir.WriteText(Path.Combine("win-bin", "ffmpeg.exe"), string.Empty);
        dir.WriteText(Path.Combine("win-bin", "ffprobe.exe"), string.Empty);
        dir.WriteText(Path.Combine("win-bin", "yt-dlp.exe"), string.Empty);

        dir.WriteText(Path.Combine("unix-bin", "ffmpeg"), string.Empty);
        dir.WriteText(Path.Combine("unix-bin", "ffprobe"), string.Empty);
        dir.WriteText(Path.Combine("unix-bin", "yt-dlp"), string.Empty);

        var missingFromFolder = ExternalToolsStartupCheck.FindMissingTools(
            new ExternalToolsOptions { BinaryFolder = windowsBinDir },
            pathEnv: string.Empty,
            pathExtEnv: ".EXE");
        Assert.Empty(missingFromFolder);

        var missingFromQuotedPath = ExternalToolsStartupCheck.FindMissingTools(
            new ExternalToolsOptions(),
            pathEnv: $"\"{windowsBinDir}\"",
            pathExtEnv: ".EXE");
        Assert.Empty(missingFromQuotedPath);

        var missingUnixTools = ExternalToolsStartupCheck.FindMissingTools(
            new ExternalToolsOptions(),
            pathEnv: unixBinDir,
            pathExtEnv: string.Empty);
        Assert.Empty(missingUnixTools);
    }

    [Fact]
    public void ResolveFFprobePath_FollowsFFmpegDirectoryOverride()
    {
        using var dir = new TestDirectory();
        var explicitDir = dir.SubDirectory("ffmpeg-bin");

        var resolved = new ExternalToolsOptions
        {
            FFmpegPath = explicitDir
        }.Resolve(dir.RootPath);

        Assert.Equal(Path.Combine(explicitDir, "ffmpeg"), resolved.ResolveFFmpegPath("ffmpeg"));
        Assert.Equal(Path.Combine(explicitDir, "ffprobe"), resolved.ResolveFFprobePath("ffprobe"));
    }

    [Fact]
    public void StartupCheck_ReportsMissingToolsWhenAbsent()
    {
        using var dir = new TestDirectory();
        var emptyDir = dir.SubDirectory("empty");

        var missing = ExternalToolsStartupCheck.FindMissingTools(
            new ExternalToolsOptions { BinaryFolder = emptyDir },
            pathEnv: string.Empty,
            pathExtEnv: ".EXE");

        Assert.Equal(["ffmpeg", "ffprobe", "yt-dlp"], missing);
    }
}

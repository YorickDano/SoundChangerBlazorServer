using SoundChanger.Core.Options;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.Services;

namespace SoundChanger.Tests.Core;

public class ExternalToolsOptionsTests
{
    [Fact]
    public void Resolve_EmptyValues_ReturnsNullsForPathResolution()
    {
        using var temp = new TempDirectory();
        var resolved = new ExternalToolsOptions().Resolve(temp.Path);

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
        using var temp = new TempDirectory();
        var resolved = new ExternalToolsOptions
        {
            BinaryFolder = "custom-bin"
        }.Resolve(temp.Path);

        var expectedFolder = Path.GetFullPath("custom-bin", temp.Path);
        Assert.Equal(expectedFolder, resolved.BinaryFolder);
        Assert.Equal(expectedFolder, resolved.GetFFmpegBinaryFolder());
        Assert.Equal(Path.Combine(expectedFolder, "yt-dlp"), resolved.ResolveYtDlpPath("yt-dlp"));
        Assert.Equal(Path.Combine(expectedFolder, "ffmpeg"), resolved.ResolveFFmpegPath("ffmpeg"));
    }

    [Fact]
    public void Resolve_BareCommandNames_PreservedAndOverrideBinaryFolder()
    {
        using var temp = new TempDirectory();
        var resolved = new ExternalToolsOptions
        {
            BinaryFolder = "custom-bin",
            YtDlpPath = "yt-dlp",
            FFmpegPath = "ffmpeg"
        }.Resolve(temp.Path);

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
        using var temp = new TempDirectory();
        var binDir = Path.Combine(temp.Path, "bin-a");
        var explicitDir = Path.Combine(temp.Path, "bin-b");
        Directory.CreateDirectory(explicitDir);

        var resolved = new ExternalToolsOptions
        {
            BinaryFolder = binDir,
            FFmpegPath = Path.Combine(explicitDir, "ffmpeg")
        }.Resolve(temp.Path);

        Assert.Equal(explicitDir, resolved.GetFFmpegBinaryFolder());
    }

    [Fact]
    public void StartupCheck_FindsToolsInConfiguredFolderOrPath()
    {
        using var temp = new TempDirectory();
        var binDir = Path.Combine(temp.Path, "bin");
        Directory.CreateDirectory(binDir);
        File.WriteAllText(Path.Combine(binDir, "ffmpeg.exe"), string.Empty);
        File.WriteAllText(Path.Combine(binDir, "ffprobe.exe"), string.Empty);
        File.WriteAllText(Path.Combine(binDir, "yt-dlp.exe"), string.Empty);

        var missingFromFolder = ExternalToolsStartupCheck.FindMissingTools(
            new ExternalToolsOptions { BinaryFolder = binDir },
            pathEnv: string.Empty,
            pathExtEnv: ".EXE");
        Assert.Empty(missingFromFolder);

        var missingFromPath = ExternalToolsStartupCheck.FindMissingTools(
            new ExternalToolsOptions(),
            pathEnv: $"\"{binDir}\"",
            pathExtEnv: ".EXE");
        Assert.Empty(missingFromPath);
    }

    [Fact]
    public void ResolveFFprobePath_FollowsFFmpegDirectoryOverride()
    {
        using var temp = new TempDirectory();
        var explicitDir = Path.Combine(temp.Path, "ffmpeg-bin");
        Directory.CreateDirectory(explicitDir);

        var resolved = new ExternalToolsOptions
        {
            FFmpegPath = explicitDir
        }.Resolve(temp.Path);

        Assert.Equal(Path.Combine(explicitDir, "ffmpeg"), resolved.ResolveFFmpegPath("ffmpeg"));
        Assert.Equal(Path.Combine(explicitDir, "ffprobe"), resolved.ResolveFFprobePath("ffprobe"));
    }

    [Fact]
    public void StartupCheck_ReportsMissingToolsWhenAbsent()
    {
        using var temp = new TempDirectory();
        var emptyDir = Path.Combine(temp.Path, "empty");
        Directory.CreateDirectory(emptyDir);

        var missing = ExternalToolsStartupCheck.FindMissingTools(
            new ExternalToolsOptions { BinaryFolder = emptyDir },
            pathEnv: string.Empty,
            pathExtEnv: ".EXE");

        Assert.Equal(["ffmpeg", "ffprobe", "yt-dlp"], missing);
    }
}

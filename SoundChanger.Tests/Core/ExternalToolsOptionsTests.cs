using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SoundChanger.Infrastructure.Options;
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
    public async Task StartupCheck_ProbesResolvedExecutablesWithVersionFlags()
    {
        using var dir = new TestDirectory();
        var binDir = dir.SubDirectory("custom-bin");
        var probed = new ConcurrentBag<(string Executable, string Arg, TimeSpan Timeout)>();
        var timeout = TimeSpan.FromSeconds(2);

        var missing = await ExternalToolsStartupCheck.CheckAsync(
            new ExternalToolsOptions { BinaryFolder = binDir },
            probeTimeout: timeout,
            probe: (executable, arg, t, _) =>
            {
                probed.Add((executable, arg, t));
                return Task.FromResult(!executable.EndsWith("yt-dlp", StringComparison.Ordinal));
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["yt-dlp"], missing);
        Assert.Contains((Path.Combine(binDir, "ffmpeg"), "-version", timeout), probed);
        Assert.Contains((Path.Combine(binDir, "ffprobe"), "-version", timeout), probed);
        Assert.Contains((Path.Combine(binDir, "yt-dlp"), "--version", timeout), probed);
    }

    [Fact]
    public async Task StartupCheck_ReportsMissingToolsWhenAbsent()
    {
        using var dir = new TestDirectory();
        var emptyDir = dir.SubDirectory("empty");

        var missing = await ExternalToolsStartupCheck.CheckAsync(
            new ExternalToolsOptions { BinaryFolder = emptyDir },
            probeTimeout: TimeSpan.FromSeconds(2),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["ffmpeg", "ffprobe", "yt-dlp"], missing);
    }

    [Fact]
    public async Task StartupCheck_ProbeExecutable_VerifiesLaunchAndExitCode()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var ct = TestContext.Current.CancellationToken;

        Assert.True(await ExternalToolsStartupCheck.ProbeExecutableAsync("dotnet", "--version", timeout, ct));
        Assert.False(await ExternalToolsStartupCheck.ProbeExecutableAsync("dotnet", "--definitely-not-a-valid-flag-46", timeout, ct));
        Assert.False(await ExternalToolsStartupCheck.ProbeExecutableAsync("definitely-nonexistent-soundchanger-tool-46", "--version", timeout, ct));
        Assert.False(await ExternalToolsStartupCheck.ProbeExecutableAsync("   ", "--version", timeout, ct));
    }

    [Fact]
    public async Task StartupCheck_InvalidTimeout_Throws()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            ExternalToolsStartupCheck.CheckAsync(
                new ExternalToolsOptions(),
                probeTimeout: TimeSpan.Zero,
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StartupCheck_LogMissingTools_LogsOsAgnosticWarningOnlyWhenMissing()
    {
        var logger = Substitute.For<ILogger>();
        var ct = TestContext.Current.CancellationToken;

        await ExternalToolsStartupCheck.CheckAsync(
            new ExternalToolsOptions(),
            logger,
            ExternalToolsStartupCheck.DefaultProbeTimeout,
            static (_, _, _, _) => Task.FromResult(true),
            ct);

        logger.DidNotReceiveWithAnyArgs().Log(
            LogLevel.Warning,
            default,
            Arg.Any<object>(),
            default,
            Arg.Any<Func<object, Exception?, string>>());

        await ExternalToolsStartupCheck.CheckAsync(
            new ExternalToolsOptions(),
            logger,
            ExternalToolsStartupCheck.DefaultProbeTimeout,
            static (exe, _, _, _) => Task.FromResult(exe == "ffmpeg"),
            ct);

        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(state =>
                state.ToString()!.Contains("ffprobe, yt-dlp", StringComparison.Ordinal)
                && state.ToString()!.Contains("PATH", StringComparison.Ordinal)
                && state.ToString()!.Contains("ExternalTools:BinaryFolder", StringComparison.Ordinal)
                && !state.ToString()!.Contains("Windows", StringComparison.OrdinalIgnoreCase)
                && !state.ToString()!.Contains("Linux", StringComparison.OrdinalIgnoreCase)
                && !state.ToString()!.Contains("winget", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }
}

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
    private static string PlatformName(string tool) =>
        OperatingSystem.IsWindows() ? tool + ".exe" : tool;

    [Fact]
    public void ToolPath_NoFolder_ReturnsPlatformFileName()
    {
        var options = new ExternalToolsOptions();

        Assert.Equal(PlatformName("yt-dlp"), options.ToolPath("yt-dlp"));
        Assert.Equal(PlatformName("ffmpeg"), options.ToolPath("ffmpeg"));
        Assert.Equal(PlatformName("ffprobe"), options.ToolPath("ffprobe"));
    }

    [Fact]
    public void ToolPath_WithFolder_Combines()
    {
        using var dir = new TestDirectory();
        var options = new ExternalToolsOptions { BinaryFolder = dir.RootPath };

        Assert.Equal(Path.Combine(dir.RootPath, PlatformName("yt-dlp")), options.ToolPath("yt-dlp"));
        Assert.Equal(Path.Combine(dir.RootPath, PlatformName("ffmpeg")), options.ToolPath("ffmpeg"));
    }

    [Fact]
    public void Resolve_RelativeFolder_IsRootedAtContentRoot()
    {
        using var dir = new TestDirectory();
        Assert.Null(new ExternalToolsOptions().Resolve(dir.RootPath).BinaryFolder);

        var resolved = new ExternalToolsOptions { BinaryFolder = "custom-bin" }.Resolve(dir.RootPath);
        Assert.Equal(Path.GetFullPath("custom-bin", dir.RootPath), resolved.BinaryFolder);
    }

    [Fact]
    public async Task StartupCheck_ProbesResolvedExecutablesWithVersionFlags()
    {
        using var dir = new TestDirectory();
        var binDir = dir.SubDirectory("custom-bin");
        var options = new ExternalToolsOptions { BinaryFolder = binDir };
        var probed = new ConcurrentBag<(string Executable, string Arg, TimeSpan Timeout)>();
        var timeout = TimeSpan.FromSeconds(2);
        var expectedYtDlp = options.ToolPath("yt-dlp");

        var missing = await ExternalToolsStartupCheck.CheckAsync(
            options,
            probeTimeout: timeout,
            probe: (executable, arg, t, _) =>
            {
                probed.Add((executable, arg, t));
                return Task.FromResult(!string.Equals(executable, expectedYtDlp, StringComparison.Ordinal));
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["yt-dlp"], missing);
        Assert.Contains((options.ToolPath("ffmpeg"), "-version", timeout), probed);
        Assert.Contains((options.ToolPath("ffprobe"), "-version", timeout), probed);
        Assert.Contains((expectedYtDlp, "--version", timeout), probed);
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
        var ffmpegExe = new ExternalToolsOptions().ToolPath("ffmpeg");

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
            (exe, _, _, _) => Task.FromResult(exe == ffmpegExe),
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

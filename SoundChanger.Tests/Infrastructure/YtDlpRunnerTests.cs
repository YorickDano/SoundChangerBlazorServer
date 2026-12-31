using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.YouTube;
using SoundChanger.Tests.Testing.Fixtures;

namespace SoundChanger.Tests.Infrastructure;

public class YtDlpRunnerTests
{
    [Fact]
    public void FailureSummary_DoesNotExposeConfiguredToolPathOrStderr()
    {
        const string stderr = "WARNING: --ffmpeg-location /private/tools/ffmpeg does not exist\n";
        var result = new YtDlpResult(1, "", stderr);

        Assert.Equal(LogRedaction.Summarize(stderr), result.ErrorSummary);
        Assert.DoesNotContain("/private", result.ErrorSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancel_KillsProcessAndChildren()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires Linux /bin/sh and /proc.");

        using var dir = new TestDirectory();
        var parentPidFile = dir.GetFilePath("parent.pid");
        var childPidFile = dir.GetFilePath("child.pid");
        var scriptPath = CreateExecutableScript(
            dir.RootPath,
            "spawn-child.sh",
            """
            #!/bin/sh
            echo $$ > parent.pid
            sleep 300 &
            echo $! > child.pid
            wait
            """);

        var runner = new YtDlpRunner(scriptPath, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var runTask = runner.RunAsync([], dir.RootPath, cts.Token);

        var parentPid = await WaitForPidFileAsync(parentPidFile, TestContext.Current.CancellationToken);
        var childPid = await WaitForPidFileAsync(childPidFile, TestContext.Current.CancellationToken);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

        Assert.True(IsDeadOrZombieLinux(parentPid), $"Parent process {parentPid} is still alive after cancel.");

        // WaitForExitAsync observes the parent only. Linux can finish delivering the
        // tree kill to the child after the parent's exit has already been reported.
        var elapsed = Stopwatch.StartNew();
        while (!IsDeadOrZombieLinux(childPid) && elapsed.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        Assert.True(IsDeadOrZombieLinux(childPid), $"Child process {childPid} is still alive after cancel.");
    }

    [Fact]
    public async Task Cancel_ReturnsOnlyAfterProcessExited()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires Linux /bin/sh.");

        using var dir = new TestDirectory();
        var pidFile = dir.GetFilePath("self.pid");
        var scriptPath = CreateExecutableScript(
            dir.RootPath,
            "sleep-self.sh",
            """
            #!/bin/sh
            echo $$ > self.pid
            exec sleep 300
            """);

        var runner = new YtDlpRunner(scriptPath, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var runTask = runner.RunAsync([], dir.RootPath, cts.Token);

        var pid = await WaitForPidFileAsync(pidFile, TestContext.Current.CancellationToken);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

        var exited = false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            exited = proc.HasExited;
        }
        catch (ArgumentException)
        {
            exited = true;
        }

        Assert.True(exited, $"Process {pid} had not exited when RunAsync propagated cancellation.");
    }

    [Fact]
    public async Task NonZeroExit_ReturnsExitCodeAndStderrSummary()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires Linux /bin/sh.");

        using var dir = new TestDirectory();
        var scriptPath = CreateExecutableScript(
            dir.RootPath,
            "fail.sh",
            """
            #!/bin/sh
            echo "ERROR: boom" >&2
            exit 1
            """);

        var runner = new YtDlpRunner(scriptPath, NullLogger.Instance);
        var result = await runner.RunAsync([], dir.RootPath, TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(LogRedaction.Summarize("ERROR: boom\n"), result.ErrorSummary);
    }

    [Fact]
    public async Task Arguments_PassedVerbatim()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Requires Linux /bin/sh.");

        using var dir = new TestDirectory();
        var scriptPath = CreateExecutableScript(
            dir.RootPath,
            "echo-args.sh",
            """
            #!/bin/sh
            for arg in "$@"; do
                printf '%s\n' "$arg"
            done
            """);

        var runner = new YtDlpRunner(scriptPath, NullLogger.Instance);
        var trickyArg = "hello \"world\" 'single' & $HOME; $(uname)";
        var result = await runner.RunAsync(
            ["--flag", trickyArg, "--", "https://www.youtube.com/watch?v=dQw4w9WgXcQ"],
            dir.RootPath,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["--flag", trickyArg, "--", "https://www.youtube.com/watch?v=dQw4w9WgXcQ"], lines);
    }

    private static string CreateExecutableScript(string dirPath, string fileName, string content)
    {
        var path = Path.Combine(dirPath, fileName);
        File.WriteAllText(path, content.ReplaceLineEndings("\n"));
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private static async Task<int> WaitForPidFileAsync(string pidFilePath, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        while (!timeoutCts.IsCancellationRequested)
        {
            if (File.Exists(pidFilePath))
            {
                var text = (await File.ReadAllTextAsync(pidFilePath, timeoutCts.Token)).Trim();
                if (int.TryParse(text, out var pid) && pid > 0)
                {
                    return pid;
                }
            }

            await Task.Delay(25, timeoutCts.Token);
        }

        throw new OperationCanceledException(timeoutCts.Token);
    }

    private static bool IsDeadOrZombieLinux(int pid)
    {
        var statPath = $"/proc/{pid}/stat";
        if (!File.Exists(statPath))
        {
            return true;
        }

        try
        {
            var stat = File.ReadAllText(statPath);
            var closeParen = stat.LastIndexOf(')');
            if (closeParen >= 0 && closeParen + 2 < stat.Length)
            {
                return stat[closeParen + 2] == 'Z';
            }

            return false;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (IOException)
        {
            return true;
        }
    }
}

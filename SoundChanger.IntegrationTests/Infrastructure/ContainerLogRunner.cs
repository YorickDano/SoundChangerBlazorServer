using DotNet.Testcontainers.Containers;

namespace SoundChanger.IntegrationTests.Infrastructure;

/// <summary>
/// Executes Docker integration test bodies and attaches container stdout/stderr to
/// xUnit's <see cref="ITestOutputHelper"/> whenever an assertion or HTTP check fails.
/// </summary>
public static class ContainerLogRunner
{
    public static Task RunWithFailureLogsAsync(
        this SoundChangerDockerFixture env,
        Func<Task> testBody,
        CancellationToken cancellationToken = default) =>
        RunWithFailureLogsCoreAsync(
            testBody,
            () => env.GetAppContainerLogsAsync(cancellationToken));

    public static Task RunWithFailureLogsAsync(
        this SoundChangerDockerFixture env,
        Func<CancellationToken, Task> testBody)
    {
        var ct = TestContext.Current.CancellationToken;
        return env.RunWithFailureLogsAsync(() => testBody(ct), ct);
    }

    public static Task RunWithFailureLogsAsync(
        this IContainer container,
        Func<Task> testBody,
        CancellationToken cancellationToken = default) =>
        RunWithFailureLogsCoreAsync(
            testBody,
            async () =>
            {
                var (stdout, stderr) = await container.GetLogsAsync(ct: cancellationToken);
                return $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}";
            });

    private static async Task RunWithFailureLogsCoreAsync(
        Func<Task> testBody,
        Func<Task<string>> readLogs)
    {
        try
        {
            await testBody();
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.SkipException)
        {
            var output = TestContext.Current.TestOutputHelper;
            if (output is not null)
            {
                try
                {
                    var logs = await readLogs();
                    output.WriteLine("--- SoundChanger Container Logs ---");
                    output.WriteLine(logs);
                }
                catch (Exception logEx)
                {
                    output.WriteLine($"Failed to capture container logs: {logEx.Message}");
                }
            }

            throw;
        }
    }
}

using System.Net;
using DotNet.Testcontainers.Containers;

namespace SoundChanger.IntegrationTests.Infrastructure;

public static class DockerTestAssertions
{
    public const string WorkspaceCookieName = "sc_ws";

    /// <summary>
    /// Executes a Docker integration test body and attaches container stdout/stderr to
    /// xUnit's <see cref="ITestOutputHelper"/> whenever an assertion or HTTP check fails.
    /// </summary>
    public static Task RunWithFailureLogsAsync(
        this SoundChangerDockerFixture env,
        Func<Task> testBody,
        CancellationToken cancellationToken = default) =>
        RunWithFailureLogsCoreAsync(
            testBody,
            () => env.GetAppContainerLogsAsync(cancellationToken));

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

    public static string ExtractSetCookie(HttpResponseMessage response, string cookieName)
    {
        Assert.True(
            response.Headers.TryGetValues("Set-Cookie", out var cookies),
            $"Expected Set-Cookie header containing '{cookieName}'.");

        var match = cookies!.FirstOrDefault(c => c.StartsWith($"{cookieName}=", StringComparison.Ordinal));
        Assert.False(string.IsNullOrWhiteSpace(match), $"Cookie '{cookieName}' not found in Set-Cookie headers.");
        return match!;
    }

    public static string ExtractCookieValue(HttpResponseMessage response, string cookieName)
    {
        var header = ExtractSetCookie(response, cookieName);
        var pair = header.Split(';')[0];
        return pair[(cookieName.Length + 1)..];
    }

    public static bool HasSetCookie(HttpResponseMessage response, string cookieName) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
        && cookies.Any(c => c.StartsWith($"{cookieName}=", StringComparison.Ordinal));

    public static void AssertHttpOnlyCookie(HttpResponseMessage response, string cookieName)
    {
        var header = ExtractSetCookie(response, cookieName);
        Assert.Contains("httponly", header, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task AssertHealthOkAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync("/health", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.Contains("ok", body, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task RunWithFailureLogsCoreAsync(
        Func<Task> testBody,
        Func<Task<string>> readLogs)
    {
        try
        {
            await testBody();
        }
        catch (Exception ex) when (!string.Equals(ex.GetType().Name, "SkipException", StringComparison.Ordinal))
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

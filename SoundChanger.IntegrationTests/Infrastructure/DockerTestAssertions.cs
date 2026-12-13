using System.Net;

namespace SoundChanger.IntegrationTests.Infrastructure;

public static class DockerTestAssertions
{
    public static async Task AssertHealthOkAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync("/health", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.Contains("ok", body, StringComparison.OrdinalIgnoreCase);
    }
}

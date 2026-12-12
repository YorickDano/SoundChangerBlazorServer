namespace SoundChanger.IntegrationTests.Infrastructure;

/// <summary>
/// Typed configuration for the Docker integration test suite.
/// When <see cref="ExternalBaseUrl"/> is provided (e.g. via <c>docker-compose.test.yml</c>),
/// tests run against the already-running container; otherwise <c>Testcontainers</c> builds and
/// manages an isolated Docker stack automatically.
/// </summary>
public sealed record TestEnvironmentConfig(
    Uri? ExternalBaseUrl,
    Uri? ExternalWireMockAdminUrl,
    string? PrebuiltImageName)
{
    public const string BaseUrlEnvVar = "TEST_BASE_URL";
    public const string WireMockUrlEnvVar = "WIREMOCK_ADMIN_URL";
    public const string PrebuiltImageEnvVar = "SOUNDCHANGER_TEST_IMAGE";

    public bool IsExternalMode => ExternalBaseUrl is not null;

    public static TestEnvironmentConfig FromEnvironment()
    {
        var baseUrl = ParseOptionalUri(Environment.GetEnvironmentVariable(BaseUrlEnvVar));
        var wireMockUrl = ParseOptionalUri(Environment.GetEnvironmentVariable(WireMockUrlEnvVar));
        var prebuiltImage = Environment.GetEnvironmentVariable(PrebuiltImageEnvVar);

        return new TestEnvironmentConfig(
            baseUrl,
            wireMockUrl,
            string.IsNullOrWhiteSpace(prebuiltImage) ? null : prebuiltImage.Trim());
    }

    private static Uri? ParseOptionalUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
            ? uri
            : throw new InvalidOperationException($"Invalid URI in test environment variable: '{raw}'.");
    }
}

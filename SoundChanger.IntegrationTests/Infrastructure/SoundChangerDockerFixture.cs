using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;

namespace SoundChanger.IntegrationTests.Infrastructure;

public sealed record ContainerExecOutput(long ExitCode, string Stdout, string Stderr);

/// <summary>
/// Shared collection fixture managing the default SoundChanger Docker stack (SUT + WireMock
/// with isolated ephemeral volumes for App_Data and DataProtectionKeys).
/// Switches automatically between <c>docker-compose.test.yml</c> external URL mode
/// and self-contained <c>Testcontainers</c> mode.
/// </summary>
public sealed class SoundChangerDockerFixture : IAsyncLifetime
{
    private const string WireMockImage = "wiremock/wiremock:3.12.1";
    private const int WireMockPort = 8080;
    private const string WireMockAlias = "oauth-mock";

    private readonly TestEnvironmentConfig _config = TestEnvironmentConfig.FromEnvironment();
    private ContainerVolumePair? _volumes;
    private INetwork? _network;
    private IContainer? _wireMockContainer;
    private IContainer? _appContainer;
    private WireMockAdminClient? _wireMockClient;

    public Uri BaseAddress { get; private set; } = null!;

    public WireMockAdminClient? WireMock => _wireMockClient;

    public bool SupportsContainerControl => !_config.IsExternalMode;

    public Task<string> GetAppImageNameAsync(CancellationToken cancellationToken = default) =>
        DockerImageProvider.EnsureImageAsync(_config, cancellationToken);

    public async ValueTask InitializeAsync()
    {
        if (_config.IsExternalMode)
        {
            BaseAddress = _config.ExternalBaseUrl!;
            if (_config.ExternalWireMockAdminUrl is not null)
            {
                _wireMockClient = new WireMockAdminClient(_config.ExternalWireMockAdminUrl);
            }

            await WaitForExternalHealthAsync();
            return;
        }

        var imageName = await DockerImageProvider.EnsureImageAsync(_config);
        _volumes = await ContainerVolumePair.CreateAsync();

        _network = new NetworkBuilder()
            .WithName($"soundchanger-it-{Guid.NewGuid():N}")
            .Build();
        await _network.CreateAsync();

        _wireMockContainer = new ContainerBuilder(WireMockImage)
            .WithNetwork(_network)
            .WithNetworkAliases(WireMockAlias)
            .WithPortBinding(WireMockPort, assignRandomHostPort: true)
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilHttpRequestIsSucceeded(r => r
                        .ForPort(WireMockPort)
                        .ForPath("/__admin/health")))
            .Build();
        await _wireMockContainer.StartAsync();

        _wireMockClient = new WireMockAdminClient(ContainerClientFactory.GetHttpBaseUri(_wireMockContainer, WireMockPort));
        await StubDefaultUserInfoAsync();

        _appContainer = new SoundChangerContainerBuilder(imageName)
            .WithNetwork(_network)
            .WithVolumes(_volumes)
            .WithGoogleOAuth(
                clientId: "docker-test-client-id",
                clientSecret: "docker-test-client-secret",
                authUrl: $"http://{WireMockAlias}:{WireMockPort}/o/oauth2/v2/auth",
                tokenUrl: $"http://{WireMockAlias}:{WireMockPort}/token",
                userInfoUrl: $"http://{WireMockAlias}:{WireMockPort}/userinfo")
            .Build();
        await _appContainer.StartAsync();

        BaseAddress = ContainerClientFactory.GetHttpBaseUri(_appContainer);
    }

    public HttpClient CreateClient(bool handleCookies = true, bool allowAutoRedirect = false) =>
        ContainerClientFactory.Create(BaseAddress, handleCookies, allowAutoRedirect);

    public async Task ResetWireMockAsync(CancellationToken cancellationToken = default)
    {
        if (_wireMockClient is null)
        {
            return;
        }

        await _wireMockClient.ResetAsync(cancellationToken);
        await StubDefaultUserInfoAsync(cancellationToken);
    }

    private Task StubDefaultUserInfoAsync(CancellationToken cancellationToken = default) =>
        _wireMockClient!.StubJsonGetAsync(
            "/userinfo",
            """{"id":"docker-test-sub","sub":"docker-test-sub","email":"docker-test@example.com","email_verified":true,"verified_email":true}""",
            cancellationToken: cancellationToken);

    public async Task<string> GetAppContainerLogsAsync(CancellationToken cancellationToken = default)
    {
        if (_appContainer is null)
        {
            return "(External mode — inspect logs with: docker compose -f docker-compose.test.yml logs soundchanger-sut)";
        }

        var (stdout, stderr) = await _appContainer.GetLogsAsync(ct: cancellationToken);
        return $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}";
    }

    public async Task<ContainerExecOutput> ExecInAppContainerAsync(
        IList<string> command,
        CancellationToken cancellationToken = default)
    {
        if (_appContainer is null)
        {
            throw new InvalidOperationException("Container exec is only available in Testcontainers mode.");
        }

        var result = await _appContainer.ExecAsync(command, cancellationToken);
        return new ContainerExecOutput(result.ExitCode ?? -1, result.Stdout, result.Stderr);
    }

    public async ValueTask DisposeAsync()
    {
        _wireMockClient?.Dispose();

        if (_appContainer is not null)
        {
            await _appContainer.DisposeAsync();
        }

        if (_wireMockContainer is not null)
        {
            await _wireMockContainer.DisposeAsync();
        }

        if (_network is not null)
        {
            await _network.DisposeAsync();
        }

        if (_volumes is not null)
        {
            await _volumes.DisposeAsync();
        }
    }

    private async Task WaitForExternalHealthAsync()
    {
        using var client = CreateClient(handleCookies: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        while (!cts.IsCancellationRequested)
        {
            try
            {
                using var response = await client.GetAsync("/health", cts.Token);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Container still booting.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cts.Token);
        }

        throw new TimeoutException($"Target container at '{BaseAddress}' did not pass /health within 30 seconds.");
    }
}

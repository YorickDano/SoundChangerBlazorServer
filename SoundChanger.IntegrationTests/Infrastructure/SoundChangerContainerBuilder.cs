using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using DotNet.Testcontainers.Volumes;

namespace SoundChanger.IntegrationTests.Infrastructure;

/// <summary>
/// Clean fluent builder for launching the real SoundChanger Docker container with
/// production-equivalent settings and explicit health readiness waiting.
/// </summary>
public sealed class SoundChangerContainerBuilder
{
    public const int ContainerHttpPort = 8080;

    private readonly string _imageName;
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal)
    {
        ["ASPNETCORE_ENVIRONMENT"] = "Production",
        ["ASPNETCORE_HTTP_PORTS"] = ContainerHttpPort.ToString(),
        ["HttpsRedirection__Enabled"] = "false"
    };
    private readonly List<(IVolume Volume, string ContainerPath)> _volumeMounts = [];
    private byte[]? _certificate;
    private INetwork? _network;
    private string? _networkAlias;
    private bool _useContainerHealthcheckWait;
    private string? _hardenedTmpfsOptions;

    public SoundChangerContainerBuilder(string imageName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageName);
        _imageName = imageName;
    }

    public SoundChangerContainerBuilder WithEnvironment(string key, string value)
    {
        _environment[key] = value;
        return this;
    }

    public SoundChangerContainerBuilder WithNetwork(INetwork network, string alias = "soundchanger-sut")
    {
        _network = network;
        _networkAlias = alias;
        return this;
    }

    public SoundChangerContainerBuilder WithVolumeMount(IVolume volume, string containerPath)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentException.ThrowIfNullOrWhiteSpace(containerPath);
        _volumeMounts.Add((volume, containerPath));
        return this;
    }

    public SoundChangerContainerBuilder WithVolumes(ContainerVolumePair volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        return WithVolumeMount(volumes.DataProtectionKeysVolume, "/app/DataProtectionKeys")
            .WithVolumeMount(volumes.AppDataVolume, "/app/App_Data");
    }

    public SoundChangerContainerBuilder WithGoogleOAuth(
        string clientId,
        string clientSecret,
        string authUrl,
        string tokenUrl,
        string redirectUri = "http://localhost:8080/oauthcallback")
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=SoundChanger Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _certificate = certificate.Export(X509ContentType.Pfx, password);
        _environment["DataProtection__CertificatePath"] = "/app/test-dp.pfx";
        _environment["DataProtection__CertificatePassword"] = password;
        _environment["Google__ClientId"] = clientId;
        _environment["Google__ClientSecret"] = clientSecret;
        _environment["Google__AuthUrl"] = authUrl;
        _environment["Google__TokenUrl"] = tokenUrl;
        _environment["Google__RedirectUri"] = redirectUri;
        _environment["Google__Scope"] = "https://www.googleapis.com/auth/youtube.readonly";
        return this;
    }

    public SoundChangerContainerBuilder WithRequireSignIn(params string[] allowedEmails)
    {
        _environment["Access__RequireSignIn"] = "true";
        for (var i = 0; i < allowedEmails.Length; i++)
        {
            _environment[$"Access__AllowedEmails__{i}"] = allowedEmails[i];
        }

        return this;
    }

    public SoundChangerContainerBuilder WithAllowedNetworks(params string[] cidrs)
    {
        for (var i = 0; i < cidrs.Length; i++)
        {
            _environment[$"Access__AllowedNetworks__{i}"] = cidrs[i];
        }

        return this;
    }

    public SoundChangerContainerBuilder WithReverseProxy(params string[] knownNetworks)
    {
        _environment["ReverseProxy__Enabled"] = "true";
        for (var i = 0; i < knownNetworks.Length; i++)
        {
            _environment[$"ReverseProxy__KnownNetworks__{i}"] = knownNetworks[i];
        }

        return this;
    }

    public SoundChangerContainerBuilder WithContainerHealthcheckWait()
    {
        _useContainerHealthcheckWait = true;
        return this;
    }

    public SoundChangerContainerBuilder WithHardenedRuntime(string tmpfsOptions = "rw,size=64m,noexec,nosuid,nodev")
    {
        _hardenedTmpfsOptions = tmpfsOptions;
        return this;
    }

    public IContainer Build()
    {
        var builder = new ContainerBuilder(_imageName)
            .WithPortBinding(ContainerHttpPort, assignRandomHostPort: true);

        if (_certificate is not null)
        {
            builder = builder.WithResourceMapping(_certificate, FilePath.Of(_environment["DataProtection__CertificatePath"]),
                1654, 1654, UnixFileModes.UserRead);
        }

        foreach (var (key, value) in _environment)
        {
            builder = builder.WithEnvironment(key, value);
        }

        if (_network is not null)
        {
            builder = builder.WithNetwork(_network);
            if (!string.IsNullOrWhiteSpace(_networkAlias))
            {
                builder = builder.WithNetworkAliases(_networkAlias);
            }
        }

        foreach (var (volume, containerPath) in _volumeMounts)
        {
            builder = builder.WithVolumeMount(volume, containerPath);
        }

        if (_hardenedTmpfsOptions is not null)
        {
            var tmpfsOptions = _hardenedTmpfsOptions;
            builder = builder.WithCreateParameterModifier(parameters =>
            {
                parameters.HostConfig ??= new();
                parameters.HostConfig.ReadonlyRootfs = true;
                parameters.HostConfig.CapDrop = ["ALL"];
                parameters.HostConfig.SecurityOpt = ["no-new-privileges:true"];
                parameters.HostConfig.Tmpfs = new Dictionary<string, string>
                {
                    ["/tmp"] = tmpfsOptions
                };
            });
        }

        builder = _useContainerHealthcheckWait
            ? builder.WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilCommandIsCompleted(
                        "/usr/local/bin/healthcheck",
                        w => w.WithTimeout(TimeSpan.FromMinutes(1))))
            : builder.WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilHttpRequestIsSucceeded(r => r
                        .ForPort(ContainerHttpPort)
                        .ForPath("/health")
                        .ForStatusCode(HttpStatusCode.OK)));

        return builder.Build();
    }
}

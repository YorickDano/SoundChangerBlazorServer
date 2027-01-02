using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Volumes;

namespace SoundChanger.IntegrationTests.Infrastructure;

/// <summary>
/// Fluent builder for launching the SoundChanger production container with hardened defaults
/// (read-only rootfs, <c>cap_drop: ALL</c>, <c>no-new-privileges</c>, non-exec <c>/tmp</c> tmpfs,
/// 2 GB memory, 2 CPUs, 256 PIDs) matching <c>docker-compose.yml</c> and explicit health readiness waiting.
/// When <see cref="WithGoogleOAuth"/> is used, dispose the builder only after built containers have started.
/// </summary>
public sealed class SoundChangerContainerBuilder : IDisposable
{
    public const int ContainerHttpPort = 8080;
    public const string DefaultHardenedTmpfsOptions = "rw,size=64m,noexec,nosuid,nodev";
    public const long DefaultMemoryLimitBytes = 2L * 1024 * 1024 * 1024;
    public const long DefaultNanoCpus = 2_000_000_000L;
    public const long DefaultPidsLimit = 256L;

    private readonly string _imageName;
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal)
    {
        ["ASPNETCORE_ENVIRONMENT"] = "Production",
        ["ASPNETCORE_HTTP_PORTS"] = ContainerHttpPort.ToString(),
        ["HttpsRedirection__Enabled"] = "false"
    };
    private readonly List<(IVolume Volume, string ContainerPath)> _volumeMounts = [];
    private string? _certificateHostPath;
    private bool _useContainerHealthcheckWait;
    private string _hardenedTmpfsOptions = DefaultHardenedTmpfsOptions;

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
        string tokenUrl)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=SoundChanger Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var certBytes = certificate.Export(X509ContentType.Pfx, password);

        CleanupCertificateFile();
        var hostPath = Path.Combine(Path.GetTempPath(), $"soundchanger-it-dp-{Guid.NewGuid():N}.pfx");
        File.WriteAllBytes(hostPath, certBytes);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                hostPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        _certificateHostPath = hostPath;
        _environment["DataProtection__CertificatePath"] = "/run/secrets/dp-cert.pfx";
        _environment["DataProtection__CertificatePassword"] = password;
        _environment["Google__ClientId"] = clientId;
        _environment["Google__ClientSecret"] = clientSecret;
        _environment["Google__AuthUrl"] = authUrl;
        _environment["Google__TokenUrl"] = tokenUrl;
        return this;
    }

    public SoundChangerContainerBuilder WithContainerHealthcheckWait()
    {
        _useContainerHealthcheckWait = true;
        return this;
    }

    public SoundChangerContainerBuilder WithTmpfsOptions(string tmpfsOptions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tmpfsOptions);
        _hardenedTmpfsOptions = tmpfsOptions;
        return this;
    }

    public IContainer Build()
    {
        var builder = new ContainerBuilder(_imageName)
            .WithPortBinding(ContainerHttpPort, assignRandomHostPort: true);

        if (_certificateHostPath is not null)
        {
            // Docker Engine rejects PutContainerArchive (WithResourceMapping) on ReadonlyRootfs=true;
            // bind-mount read-only just like production docker-compose.yml.
            builder = builder.WithBindMount(_certificateHostPath, _environment["DataProtection__CertificatePath"], AccessMode.ReadOnly);
        }

        foreach (var (key, value) in _environment)
        {
            builder = builder.WithEnvironment(key, value);
        }

        foreach (var (volume, containerPath) in _volumeMounts)
        {
            builder = builder.WithVolumeMount(volume, containerPath);
        }

        var tmpfsOptions = _hardenedTmpfsOptions;
        builder = builder.WithCreateParameterModifier(parameters =>
        {
            parameters.HostConfig ??= new();
            parameters.HostConfig.ReadonlyRootfs = true;
            parameters.HostConfig.CapDrop = ["ALL"];
            parameters.HostConfig.SecurityOpt = ["no-new-privileges:true"];
            parameters.HostConfig.Memory = DefaultMemoryLimitBytes;
            parameters.HostConfig.NanoCPUs = DefaultNanoCpus;
            parameters.HostConfig.PidsLimit = DefaultPidsLimit;
            parameters.HostConfig.Tmpfs = new Dictionary<string, string>
            {
                ["/tmp"] = tmpfsOptions
            };
        });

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

    public void Dispose() => CleanupCertificateFile();

    private void CleanupCertificateFile()
    {
        if (_certificateHostPath is null)
        {
            return;
        }

        try
        {
            File.Delete(_certificateHostPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
        finally
        {
            _certificateHostPath = null;
        }
    }
}

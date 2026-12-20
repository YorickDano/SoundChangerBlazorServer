using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using SoundChanger.Tests.Testing.Attributes;
using SoundChanger.Tests.Testing.Fixtures;
using SoundChangerBlazorServer.DependencyInjection;

namespace SoundChanger.Tests.Security;

[TestCategory(TestCategory.Unit)]
public class DataProtectionConfigurationTests
{
    [Fact]
    public void AddSoundChanger_WithoutCertificate_StoresKeysUnencryptedConsistentlyAcrossPlatforms()
    {
        using var dir = new TestDirectory();
        var keysPath = dir.GetFilePath("keys");
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Storage:AudioPath"] = dir.SubDirectory("audio"),
            ["DataProtection:KeysPath"] = keysPath,
            ["Storage:DatabasePath"] = dir.GetFilePath("cache.db")
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSoundChanger(config, CreateHostEnvironment(dir.RootPath));

        using var provider = services.BuildServiceProvider();
        var protector = provider.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("SoundChanger.Test");

        var ciphertext = protector.Protect("secret-token-value");
        Assert.Equal("secret-token-value", protector.Unprotect(ciphertext));

        var keyFiles = Directory.GetFiles(keysPath, "key-*.xml");
        Assert.NotEmpty(keyFiles);
        var keyXml = File.ReadAllText(keyFiles[0]);
        Assert.DoesNotContain("encryptedSecret", keyXml, StringComparison.Ordinal);
    }

    [Fact]
    public void AddSoundChanger_WithPfxCertificate_EncryptsKeysOnDiskAcrossPlatforms()
    {
        using var dir = new TestDirectory();
        var keysPath = dir.GetFilePath("keys");
        var pfxPath = dir.GetFilePath("dp-cert.pfx");
        const string password = "test-cert-password-123";

        using (var rsa = RSA.Create(2048))
        {
            var request = new CertificateRequest(
                "CN=SoundChanger-DataProtection-Test",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var now = DateTimeOffset.UtcNow;
            using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
            File.WriteAllBytes(pfxPath, cert.Export(X509ContentType.Pfx, password));
        }

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Storage:AudioPath"] = dir.SubDirectory("audio"),
            ["DataProtection:KeysPath"] = keysPath,
            ["DataProtection:CertificatePath"] = pfxPath,
            ["DataProtection:CertificatePassword"] = password,
            ["Storage:DatabasePath"] = dir.GetFilePath("cache.db")
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSoundChanger(config, CreateHostEnvironment(dir.RootPath));

        using var provider = services.BuildServiceProvider();
        var protector = provider.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("SoundChanger.Test");

        var ciphertext = protector.Protect("secret-token-value");
        Assert.Equal("secret-token-value", protector.Unprotect(ciphertext));

        var keyFiles = Directory.GetFiles(keysPath, "key-*.xml");
        Assert.NotEmpty(keyFiles);
        var keyXml = File.ReadAllText(keyFiles[0]);
        Assert.Contains("encryptedSecret", keyXml, StringComparison.Ordinal);
    }

    [Fact]
    public void AddSoundChanger_RequireCertificateInProduction_ThrowsWhenMissing_AllowsDevelopment()
    {
        using var dir = new TestDirectory();
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Storage:AudioPath"] = dir.SubDirectory("audio"),
            ["DataProtection:KeysPath"] = dir.GetFilePath("keys"),
            ["DataProtection:RequireCertificate"] = "true",
            ["Storage:DatabasePath"] = dir.GetFilePath("cache.db")
        });

        var prodServices = new ServiceCollection();
        prodServices.AddLogging();
        Assert.Throws<InvalidOperationException>(() =>
            prodServices.AddSoundChanger(config, CreateHostEnvironment(dir.RootPath, Environments.Production)));

        var devServices = new ServiceCollection();
        devServices.AddLogging();
        devServices.AddSoundChanger(config, CreateHostEnvironment(dir.RootPath, Environments.Development));
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static IWebHostEnvironment CreateHostEnvironment(
        string contentRootPath,
        string environmentName = "Production")
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ApplicationName.Returns("SoundChangerBlazorServer");
        env.EnvironmentName.Returns(environmentName);
        env.ContentRootPath.Returns(contentRootPath);
        env.WebRootPath.Returns(Path.Combine(contentRootPath, "wwwroot"));
        env.ContentRootFileProvider.Returns(new NullFileProvider());
        env.WebRootFileProvider.Returns(new NullFileProvider());
        return env;
    }
}

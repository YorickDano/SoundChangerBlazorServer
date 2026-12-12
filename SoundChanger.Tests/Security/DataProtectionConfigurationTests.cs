using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using SoundChanger.Tests.TestHelpers;
using SoundChangerBlazorServer.DependencyInjection;

namespace SoundChanger.Tests.Security;

public class DataProtectionConfigurationTests
{
    [Fact]
    public void AddSoundChanger_WithoutCertificate_MarksKeysUnencryptedConsistentlyAcrossPlatforms()
    {
        using var temp = new TempDirectory();
        var keysPath = Path.Combine(temp.Path, "keys");
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["DataProtection:KeysPath"] = keysPath,
            ["YoutubeCache:DatabasePath"] = Path.Combine(temp.Path, "cache.db")
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSoundChanger(config, new FakeWebHostEnvironment(temp.Path), out var unencrypted);

        Assert.True(unencrypted);
    }

    [Fact]
    public void AddSoundChanger_WithPfxCertificate_EncryptsKeysOnDiskAcrossPlatforms()
    {
        using var temp = new TempDirectory();
        var keysPath = Path.Combine(temp.Path, "keys");
        var pfxPath = Path.Combine(temp.Path, "dp-cert.pfx");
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
            ["DataProtection:KeysPath"] = keysPath,
            ["DataProtection:CertificatePath"] = pfxPath,
            ["DataProtection:CertificatePassword"] = password,
            ["YoutubeCache:DatabasePath"] = Path.Combine(temp.Path, "cache.db")
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSoundChanger(config, new FakeWebHostEnvironment(temp.Path), out var unencrypted);

        Assert.False(unencrypted);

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

    private static IConfiguration BuildConfig(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private sealed class FakeWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "SoundChangerBlazorServer";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.Combine(contentRootPath, "wwwroot");
        public string EnvironmentName { get; set; } = "Production";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

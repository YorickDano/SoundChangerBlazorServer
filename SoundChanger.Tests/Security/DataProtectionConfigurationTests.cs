using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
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
        var pfxPath = TestCertificate.WritePfx(dir);

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Storage:AudioPath"] = dir.SubDirectory("audio"),
            ["DataProtection:KeysPath"] = keysPath,
            ["DataProtection:CertificatePath"] = pfxPath,
            ["DataProtection:CertificatePassword"] = TestCertificate.Password,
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

    [Theory]
    [InlineData("Production", true, null, true)]
    [InlineData("Staging", true, null, true)]
    [InlineData("Development", true, null, false)]
    [InlineData("Production", true, "false", false)]
    [InlineData("Production", false, null, false)]
    public void MissingCertificate_RespectsGoogleConfigurationAndEnvironment(
        string environment, bool googleConfigured, string? requireCertificate, bool shouldFail)
    {
        using var dir = new TestDirectory();
        var values = new Dictionary<string, string?>
        {
            ["Google:ClientId"] = googleConfigured ? "client" : "",
            ["Google:ClientSecret"] = googleConfigured ? "secret" : ""
        };
        if (requireCertificate is not null)
        {
            values["DataProtection:RequireCertificate"] = requireCertificate;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        var config = BuildConfig(values);
        var host = CreateHostEnvironment(dir.RootPath, environment);
        if (shouldFail)
        {
            var error = Assert.Throws<InvalidOperationException>(() => services.AddSoundChanger(config, host));
            Assert.Contains("DataProtection:CertificatePath", error.Message);
            Assert.Contains("RequireCertificate=false", error.Message);
        }
        else
        {
            services.AddSoundChanger(config, host);
        }
    }

    [Fact]
    public void KeyScan_CountsOnlyPlaintextKeysAndContinuesPastUnreadableFiles()
    {
        using var dir = new TestDirectory();
        var locked = dir.WriteText("key-locked.xml", "<key />");
        using var handle = File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        dir.WriteText("key-plain.xml", "<key><masterKey /></key>");
        dir.WriteText("key-encrypted.xml", "<key><encryptedSecret /></key>");
        dir.WriteText("other.xml", "<ignored />");

        Assert.Equal(1, WebApplicationExtensions.CountUnencryptedDataProtectionKeys(dir.RootPath, NullLogger.Instance));
        Assert.Equal(0, WebApplicationExtensions.CountUnencryptedDataProtectionKeys(dir.GetFilePath("missing"), NullLogger.Instance));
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

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SoundChanger.Tests.Testing.Fixtures;

internal static class TestCertificate
{
    public const string Password = "test-cert-password-123";

    public static string WritePfx(TestDirectory directory)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=SoundChanger-DataProtection-Test", rsa,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        return directory.WriteBytes("dp-cert.pfx", cert.Export(X509ContentType.Pfx, Password));
    }
}

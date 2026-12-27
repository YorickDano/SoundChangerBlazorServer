namespace SoundChangerBlazorServer.Security;

public sealed class DataProtectionSettings
{
    public const string SectionName = "DataProtection";

    public string? KeysPath { get; set; }

    public string? CertificatePath { get; set; }

    public string? CertificatePassword { get; set; }

    public bool? RequireCertificate { get; set; }
}

namespace SoundChangerBlazorServer.Security;

public sealed class AccessOptions
{
    public const string SectionName = "Access";

    public bool RequireSignIn { get; set; }

    public string[] AllowedEmails { get; set; } = [];

    public string[] AllowedNetworks { get; set; } = [];

    public bool HasEmailAllowlist =>
        AllowedEmails.Any(email => !string.IsNullOrWhiteSpace(email));

    public bool HasNetworkAllowlist =>
        AllowedNetworks.Any(network => !string.IsNullOrWhiteSpace(network));

    public bool IsEmailAllowed(string? email)
    {
        if (!HasEmailAllowlist)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        var trimmed = email.Trim();
        return AllowedEmails.Any(allowed =>
            !string.IsNullOrWhiteSpace(allowed)
            && string.Equals(allowed.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }
}

using System.ComponentModel.DataAnnotations;
using System.Net;
using SoundChanger.Core.Services;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public sealed class AccessOptions : IValidatableObject
{
    public const string SectionName = "Access";

    public bool RequireSignIn { get; set; }

    public bool RequireSignInForDownloads { get; set; }

    public string[] AllowedEmails { get; set; } = [];

    public string[] AllowedNetworks { get; set; } = [];

    public bool HasNetworkAllowlist =>
        AllowedNetworks is not null && AllowedNetworks.Any(network => !string.IsNullOrWhiteSpace(network));

    public void EnsureDownloadAllowed(CurrentUser caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (RequireSignInForDownloads && !caller.IsAuthenticated)
        {
            throw UserFacingException.SignInRequiredForDownloadsAndExports();
        }
    }

    public bool IsEmailAllowed(string? email)
    {
        var allowedEmails = AllowedEmails;
        if (allowedEmails is null || allowedEmails.Length == 0)
        {
            return true;
        }

        var trimmedEmail = email?.Trim();
        var hasAllowlist = false;

        foreach (var allowed in allowedEmails)
        {
            if (string.IsNullOrWhiteSpace(allowed))
            {
                continue;
            }

            hasAllowlist = true;
            if (!string.IsNullOrEmpty(trimmedEmail)
                && string.Equals(allowed.Trim(), trimmedEmail, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return !hasAllowlist;
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (AllowedNetworks is null)
        {
            yield break;
        }

        foreach (var entry in AllowedNetworks)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            if (!IPNetwork.TryParse(entry.Trim(), out _))
            {
                yield return new ValidationResult(
                    $"{SectionName}:{nameof(AllowedNetworks)} contains invalid CIDR '{entry}'.",
                    [nameof(AllowedNetworks)]);
            }
        }
    }
}

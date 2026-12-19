using System.Net;
using Microsoft.Extensions.Options;
using SoundChanger.Core.Tenancy;

namespace SoundChangerBlazorServer.Security;

public sealed class AccessOptions
{
    public const string SectionName = "Access";

    public bool RequireSignIn { get; set; }

    public bool RequireSignInForDownloads { get; set; }

    public string[] AllowedEmails { get; set; } = [];

    public string[] AllowedNetworks { get; set; } = [];

    public bool HasEmailAllowlist =>
        AllowedEmails is not null && AllowedEmails.Any(email => !string.IsNullOrWhiteSpace(email));

    public bool HasNetworkAllowlist =>
        AllowedNetworks is not null && AllowedNetworks.Any(network => !string.IsNullOrWhiteSpace(network));

    public void EnsureDownloadAllowed(CurrentUser caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (RequireSignInForDownloads && !caller.IsAuthenticated)
        {
            throw SignInRequiredException.ForDownloadsAndExports();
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
}

public sealed class AccessOptionsValidator : IValidateOptions<AccessOptions>
{
    public ValidateOptionsResult Validate(string? name, AccessOptions options)
    {
        if (options.AllowedNetworks is null)
        {
            return ValidateOptionsResult.Success;
        }

        foreach (var entry in options.AllowedNetworks)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            if (!IPNetwork.TryParse(entry.Trim(), out _))
            {
                return ValidateOptionsResult.Fail(
                    $"{AccessOptions.SectionName}:{nameof(AccessOptions.AllowedNetworks)} contains invalid CIDR '{entry}'.");
            }
        }

        return ValidateOptionsResult.Success;
    }
}

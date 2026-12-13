using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using SoundChanger.Core.OAuth;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class OAuthFlowProtector : IOAuthFlowProtector
{
    public const string ProtectorPurpose = "SoundChanger.YoutubeOAuthFlow.v1";
    public static readonly TimeSpan DefaultFlowLifetime = TimeSpan.FromMinutes(10);

    private readonly IDataProtector _protector;
    private readonly TimeProvider _timeProvider;

    public OAuthFlowProtector(
        IDataProtectionProvider dataProtectionProvider,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public TimeSpan DefaultLifetime => DefaultFlowLifetime;

    public string Protect(OAuthFlowTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        var json = JsonSerializer.Serialize(ticket);
        return _protector.Protect(json);
    }

    public bool TryUnprotect(string? protectedValue, [NotNullWhen(true)] out OAuthFlowTicket? ticket)
    {
        ticket = null;
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return false;
        }

        try
        {
            var json = _protector.Unprotect(protectedValue);
            var deserialized = JsonSerializer.Deserialize<OAuthFlowTicket>(json);
            if (deserialized is null
                || string.IsNullOrWhiteSpace(deserialized.State)
                || string.IsNullOrWhiteSpace(deserialized.CodeVerifier)
                || string.IsNullOrWhiteSpace(deserialized.UserId))
            {
                return false;
            }

            if (deserialized.ExpiresAtUtc <= _timeProvider.GetUtcNow())
            {
                return false;
            }

            ticket = deserialized;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

using System.Globalization;
using System.Security.Claims;
using SoundChanger.Core.Options;
using SoundChanger.Infrastructure.Persistence;

namespace SoundChangerBlazorServer.Security;

public enum SessionVerdict
{
    Valid,
    MissingUserId,
    MissingAuthTime,
    Revoked,
    Expired
}

public static class SessionPolicy
{
    public static async Task<SessionVerdict> EvaluateAsync(
        ClaimsPrincipal? principal,
        ISessionCutoffStore cutoffs,
        WorkspaceOptions options,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cutoffs);
        ArgumentNullException.ThrowIfNull(options);

        if (principal?.Identity?.IsAuthenticated != true)
        {
            return SessionVerdict.Valid;
        }

        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return SessionVerdict.MissingUserId;
        }

        var rawAuthTime = principal.FindFirstValue(AuthConstants.AuthTimeClaim);
        if (!long.TryParse(rawAuthTime, NumberStyles.Integer, CultureInfo.InvariantCulture, out var authTimeMs))
        {
            return SessionVerdict.MissingAuthTime;
        }

        DateTimeOffset authTime;
        try
        {
            authTime = DateTimeOffset.FromUnixTimeMilliseconds(authTimeMs);
        }
        catch (ArgumentOutOfRangeException)
        {
            return SessionVerdict.MissingAuthTime;
        }

        if (now - authTime > options.MaxSessionLifetime)
        {
            return SessionVerdict.Expired;
        }

        if (await cutoffs.IsRevokedAsync(userId, authTime, cancellationToken).ConfigureAwait(false))
        {
            return SessionVerdict.Revoked;
        }

        return SessionVerdict.Valid;
    }
}

namespace SoundChanger.Infrastructure.Persistence;

public interface ISessionCutoffStore
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="authTime"/> is earlier than
    /// the user's recorded server-side revocation cutoff.
    /// </summary>
    Task<bool> IsRevokedAsync(string userId, DateTimeOffset authTime, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a per-user cutoff timestamp so sessions issued before <paramref name="notBeforeUtc"/>
    /// are rejected across all devices and circuits.
    /// </summary>
    Task RevokeAllAsync(string userId, DateTimeOffset notBeforeUtc, CancellationToken cancellationToken = default);
}

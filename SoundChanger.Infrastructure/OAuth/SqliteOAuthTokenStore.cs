using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SoundChanger.Core.Utils;
using SoundChanger.Infrastructure.Persistence;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class SqliteOAuthTokenStore : IOAuthTokenStore
{
    public const string LegacyProtectorPurpose = "SoundChanger.UserOAuthTokens.v1";
    public const string ProtectorPurpose = "SoundChanger.UserOAuthTokens.v2";

    private readonly SqliteDatabase _database;
    private readonly IDataProtector _root;
    private readonly IDataProtector _legacy;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SqliteOAuthTokenStore> _logger;

    public SqliteOAuthTokenStore(
        SqliteDatabase database,
        IDataProtectionProvider dataProtectionProvider,
        TimeProvider timeProvider,
        ILogger<SqliteOAuthTokenStore> logger)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _root = dataProtectionProvider.CreateProtector(ProtectorPurpose);
        _legacy = dataProtectionProvider.CreateProtector(LegacyProtectorPurpose);
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task StoreTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken,
        DateTimeOffset expiresAtUtc,
        string? scopes = null,
        CancellationToken cancellationToken = default) =>
        WriteTokensAsync(userId, accessToken, refreshToken, expiresAtUtc, scopes, expectedTokens: null, cancellationToken);

    public async Task<StoredOAuthTokens?> TryUpdateRefreshedTokensAsync(
        string userId,
        StoredOAuthTokens expectedTokens,
        StoredOAuthTokens refreshed,
        string? scopes = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedTokens);
        ArgumentNullException.ThrowIfNull(refreshed);
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshed.AccessToken);
        if (string.IsNullOrWhiteSpace(refreshed.RefreshToken))
        {
            refreshed = refreshed with { RefreshToken = expectedTokens.RefreshToken };
        }

        var saved = await WriteTokensAsync(userId, refreshed.AccessToken, refreshed.RefreshToken, refreshed.ExpiresAtUtc,
            scopes, expectedTokens, cancellationToken).ConfigureAwait(false);
        return saved ? refreshed : null;
    }

    private async Task<bool> WriteTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken,
        DateTimeOffset expiresAtUtc,
        string? scopes,
        StoredOAuthTokens? expectedTokens,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var protector = _root.CreateProtector(userId);
        var encryptedRefresh = string.IsNullOrWhiteSpace(refreshToken) ? null : protector.Protect(refreshToken);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        if (expectedTokens is null)
        {
            var unreadable = encryptedRefresh is null
                ? await FindUnreadableRefreshAsync(connection, userId, protector, cancellationToken).ConfigureAwait(false)
                : null;
            // NULLIF matches only the inspected ciphertext, preserving any concurrent replacement.
            command.Parameters.AddWithValue("$unreadable", (object?)unreadable ?? DBNull.Value);
        }

        // Only consent can create a connection. A refresh completing after Disconnect must leave it deleted.
        command.CommandText = expectedTokens is not null
            ? """
                UPDATE UserOAuthTokens SET
                    EncryptedAccessToken = $encryptedAccess,
                    EncryptedRefreshToken = $encryptedRefresh,
                    ExpiresAtUtc = $expiresAtUtc,
                    Scopes = COALESCE($scopes, Scopes),
                    UpdatedAtUtc = $updatedAtUtc
                WHERE UserId = $userId;
                """
            : """
                INSERT INTO UserOAuthTokens
                    (UserId, EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc, Scopes, UpdatedAtUtc)
                VALUES
                    ($userId, $encryptedAccess, $encryptedRefresh, $expiresAtUtc, $scopes, $updatedAtUtc)
                ON CONFLICT(UserId) DO UPDATE SET
                    EncryptedAccessToken = excluded.EncryptedAccessToken,
                    EncryptedRefreshToken = COALESCE(excluded.EncryptedRefreshToken,
                        NULLIF(UserOAuthTokens.EncryptedRefreshToken, $unreadable)),
                    ExpiresAtUtc = excluded.ExpiresAtUtc,
                    Scopes = COALESCE(excluded.Scopes, UserOAuthTokens.Scopes),
                    UpdatedAtUtc = excluded.UpdatedAtUtc;
                """;
        command.Parameters.AddWithValue("$userId", userId);
        command.Parameters.AddWithValue("$encryptedAccess", protector.Protect(accessToken));
        command.Parameters.AddWithValue("$encryptedRefresh", (object?)encryptedRefresh ?? DBNull.Value);
        command.Parameters.AddWithValue("$expiresAtUtc", ToUtcString(expiresAtUtc));
        command.Parameters.AddWithValue("$scopes", (object?)scopes ?? DBNull.Value);
        command.Parameters.AddWithValue("$updatedAtUtc", ToUtcString(_timeProvider.GetUtcNow()));
        return await ExecuteIfCurrentAsync(command, userId, expectedTokens, cancellationToken).ConfigureAwait(false);
    }

    // Google can omit the refresh token on consent. An unreadable one from an old key ring
    // would prevent reading the new access token, even after a successful callback.
    private static async Task<string?> FindUnreadableRefreshAsync(
        SqliteConnection connection, string userId, IDataProtector protector, CancellationToken cancellationToken)
    {
        await using var lookup = connection.CreateCommand();
        lookup.CommandText = "SELECT EncryptedRefreshToken FROM UserOAuthTokens WHERE UserId = $userId;";
        lookup.Parameters.AddWithValue("$userId", userId);
        if (await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string previous)
        {
            return null;
        }

        try
        {
            protector.Unprotect(previous);
            return null;
        }
        catch (CryptographicException)
        {
            return previous;
        }
    }

    public async Task<bool> HasTokensAsync(string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM UserOAuthTokens WHERE UserId = $userId;";
        command.Parameters.AddWithValue("$userId", userId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    public async Task<StoredOAuthTokens?> GetTokensAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadTokensAsync(connection, null, userId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<StoredOAuthTokens?> ReadTokensAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string userId, CancellationToken cancellationToken)
    {
        string? encryptedAccess;
        string? encryptedRefresh;
        string expiresAtRaw;

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc
                FROM UserOAuthTokens
                WHERE UserId = $userId;
                """;
            command.Parameters.AddWithValue("$userId", userId);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            encryptedAccess = reader.IsDBNull(0) ? null : reader.GetString(0);
            encryptedRefresh = reader.IsDBNull(1) ? null : reader.GetString(1);
            expiresAtRaw = reader.GetString(2);
        }

        var expiresAtUtc = DateTimeOffset.TryParse(
            expiresAtRaw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed.ToUniversalTime()
            : DateTimeOffset.MinValue;

        try
        {
            var protector = _root.CreateProtector(userId);
            return new StoredOAuthTokens(
                string.IsNullOrWhiteSpace(encryptedAccess) ? null : protector.Unprotect(encryptedAccess),
                string.IsNullOrWhiteSpace(encryptedRefresh) ? null : protector.Unprotect(encryptedRefresh),
                expiresAtUtc);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning("Cannot decrypt OAuth tokens for {UserSummary} ({ErrorType}). Check the Data Protection key ring.",
                LogRedaction.Summarize(userId), ex.GetType().Name);
            return null;
        }
    }

    public Task<bool> ClearTokensAsync(string userId, StoredOAuthTokens expectedTokens, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedTokens);
        return DeleteTokensAsync(userId, expectedTokens, cancellationToken);
    }

    public Task ClearTokensAsync(string userId, CancellationToken cancellationToken = default) =>
        DeleteTokensAsync(userId, null, cancellationToken);

    private async Task<bool> DeleteTokensAsync(string userId, StoredOAuthTokens? expectedTokens, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM UserOAuthTokens WHERE UserId = $userId;";
        command.Parameters.AddWithValue("$userId", userId);
        return await ExecuteIfCurrentAsync(command, userId, expectedTokens, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ExecuteIfCurrentAsync(
        SqliteCommand command, string userId, StoredOAuthTokens? expectedTokens, CancellationToken cancellationToken)
    {
        if (expectedTokens is null)
        {
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }

        // Data Protection randomizes ciphertext. Hold the SQLite writer lock from comparison through mutation.
        var connection = command.Connection!;
        using var transaction = connection.BeginTransaction(deferred: false);
        command.Transaction = transaction;
        var current = await ReadTokensAsync(connection, transaction, userId, cancellationToken).ConfigureAwait(false);
        if (current != expectedTokens)
        {
            return false;
        }

        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        return changed == 1;
    }

    public async Task<int> PurgeStaleAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM UserOAuthTokens WHERE UpdatedAtUtc < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", ToUtcString(cutoff));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // TODO(v1-purpose): remove this migration and the legacy protector 180 days after the v2 release.
    public async Task<(int Migrated, int Undecryptable)> MigrateLegacyProtectionAsync(CancellationToken cancellationToken)
    {
        // Stream a WAL snapshot on a separate connection so writes never disturb the reader.
        await using var source = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var destination = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var select = source.CreateCommand();
        select.CommandText = "SELECT UserId, EncryptedAccessToken, EncryptedRefreshToken FROM UserOAuthTokens;";
        await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        int migrated = 0, undecryptable = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var userId = reader.GetString(0);
            var protector = _root.CreateProtector(userId);
            var access = reader.IsDBNull(1) ? null : reader.GetString(1);
            var refresh = reader.IsDBNull(2) ? null : reader.GetString(2);
            string? newAccess, newRefresh;
            try
            {
                newAccess = Upgrade(access, protector);
                newRefresh = Upgrade(refresh, protector);
            }
            catch (CryptographicException)
            {
                undecryptable++;
                continue;
            }

            if (newAccess == access && newRefresh == refresh)
            {
                continue;
            }

            // Preserve the activity timestamp and skip concurrent refresh, reconnect or disconnect.
            await using var update = destination.CreateCommand();
            update.CommandText = """
                UPDATE UserOAuthTokens SET EncryptedAccessToken = $access, EncryptedRefreshToken = $refresh
                WHERE UserId = $id AND EncryptedAccessToken IS $oldAccess AND EncryptedRefreshToken IS $oldRefresh;
                """;
            update.Parameters.AddWithValue("$id", userId);
            update.Parameters.AddWithValue("$oldAccess", (object?)access ?? DBNull.Value);
            update.Parameters.AddWithValue("$oldRefresh", (object?)refresh ?? DBNull.Value);
            update.Parameters.AddWithValue("$access", (object?)newAccess ?? DBNull.Value);
            update.Parameters.AddWithValue("$refresh", (object?)newRefresh ?? DBNull.Value);
            migrated += await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return (migrated, undecryptable);
    }

    private string? Upgrade(string? encrypted, IDataProtector protector)
    {
        // Older databases may contain an empty field alongside a valid token.
        if (string.IsNullOrWhiteSpace(encrypted))
        {
            return encrypted;
        }

        try
        {
            protector.Unprotect(encrypted);
            return encrypted;
        }
        catch (CryptographicException)
        {
            return protector.Protect(_legacy.Unprotect(encrypted));
        }
    }

    private static string ToUtcString(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}

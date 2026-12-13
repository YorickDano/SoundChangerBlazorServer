using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SoundChanger.Core.OAuth;
using SoundChanger.Core.Services.Interfaces;
using SoundChanger.Infrastructure.Persistence;

namespace SoundChanger.Infrastructure.OAuth;

public sealed class SqliteOAuthTokenStore : IOAuthTokenStore
{
    public const string ProtectorPurpose = "SoundChanger.UserOAuthTokens.v1";
    private static readonly TimeSpan MemoryCacheLifetime = TimeSpan.FromMinutes(5);

    private readonly SqliteDatabase _database;
    private readonly IDataProtector _protector;
    private readonly IMemoryCache? _cache;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SqliteOAuthTokenStore> _logger;

    public SqliteOAuthTokenStore(
        SqliteDatabase database,
        IDataProtectionProvider dataProtectionProvider,
        IMemoryCache? cache = null,
        TimeProvider? timeProvider = null,
        ILogger<SqliteOAuthTokenStore>? logger = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
        _cache = cache;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<SqliteOAuthTokenStore>.Instance;
    }

    public async Task StoreTokensAsync(
        string userId,
        string accessToken,
        string? refreshToken,
        DateTimeOffset expiresAtUtc,
        string? scopes = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var normalizedExpiry = expiresAtUtc.ToUniversalTime();
        var nowIso = _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

        var encryptedAccess = _protector.Protect(accessToken);
        var encryptedRefresh = string.IsNullOrWhiteSpace(refreshToken)
            ? null
            : _protector.Protect(refreshToken);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        // Ensure the parent Users row exists so foreign key constraints always hold.
        await using (var ensureUserCommand = connection.CreateCommand())
        {
            ensureUserCommand.Transaction = transaction;
            ensureUserCommand.CommandText = """
                INSERT OR IGNORE INTO Users (UserId, CreatedAtUtc, LastSeenAtUtc)
                VALUES ($userId, $now, $now);
                """;
            ensureUserCommand.Parameters.AddWithValue("$userId", userId);
            ensureUserCommand.Parameters.AddWithValue("$now", nowIso);
            await ensureUserCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // ON CONFLICT preserves any previously stored refresh token via COALESCE when Google omits refresh_token.
        await using (var upsertCommand = connection.CreateCommand())
        {
            upsertCommand.Transaction = transaction;
            upsertCommand.CommandText = """
                INSERT INTO UserOAuthTokens
                    (UserId, EncryptedAccessToken, EncryptedRefreshToken, ExpiresAtUtc, Scopes, UpdatedAtUtc)
                VALUES
                    ($userId, $encryptedAccess, $encryptedRefresh, $expiresAtUtc, $scopes, $updatedAtUtc)
                ON CONFLICT(UserId) DO UPDATE SET
                    EncryptedAccessToken = excluded.EncryptedAccessToken,
                    EncryptedRefreshToken = COALESCE(excluded.EncryptedRefreshToken, UserOAuthTokens.EncryptedRefreshToken),
                    ExpiresAtUtc = excluded.ExpiresAtUtc,
                    Scopes = COALESCE(excluded.Scopes, UserOAuthTokens.Scopes),
                    UpdatedAtUtc = excluded.UpdatedAtUtc;
                """;
            upsertCommand.Parameters.AddWithValue("$userId", userId);
            upsertCommand.Parameters.AddWithValue("$encryptedAccess", encryptedAccess);
            upsertCommand.Parameters.AddWithValue("$encryptedRefresh", (object?)encryptedRefresh ?? DBNull.Value);
            upsertCommand.Parameters.AddWithValue("$expiresAtUtc", normalizedExpiry.ToString("O", CultureInfo.InvariantCulture));
            upsertCommand.Parameters.AddWithValue("$scopes", (object?)scopes ?? DBNull.Value);
            upsertCommand.Parameters.AddWithValue("$updatedAtUtc", nowIso);

            await upsertCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        _cache?.Remove(GetCacheKey(userId));
    }

    public async Task<StoredOAuthTokens?> GetTokensAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var cacheKey = GetCacheKey(userId);
        if (_cache is not null && _cache.TryGetValue<StoredOAuthTokens>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        string? encryptedAccess;
        string? encryptedRefresh;
        string expiresAtRaw;

        await using (var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = connection.CreateCommand())
        {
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
            var accessToken = string.IsNullOrWhiteSpace(encryptedAccess)
                ? null
                : _protector.Unprotect(encryptedAccess);
            var refreshToken = string.IsNullOrWhiteSpace(encryptedRefresh)
                ? null
                : _protector.Unprotect(encryptedRefresh);

            var tokens = new StoredOAuthTokens(accessToken, refreshToken, expiresAtUtc);
            _cache?.Set(cacheKey, tokens, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = MemoryCacheLifetime,
                Size = 1
            });
            return tokens;
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not unprotect stored OAuth tokens for user '{UserId}'; clearing unusable token row.",
                userId);
            await ClearTokensAsync(userId, cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    public async Task ClearTokensAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM UserOAuthTokens WHERE UserId = $userId;";
        command.Parameters.AddWithValue("$userId", userId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        _cache?.Remove(GetCacheKey(userId));
    }

    private static string GetCacheKey(string userId) => $"oauth:tokens:{userId}";
}

using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace SoundChanger.Core.Tenancy;

public static class WorkspaceKey
{
    public const string GuestPrefix = "g_";
    public const string UserPrefix = "u_";

    private static readonly SearchValues<char> ValidCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");

    public static string CreateGuest()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return GuestPrefix + Base64Url.EncodeToString(bytes);
    }

    public static string ForUser(string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userId));
        return UserPrefix + Base64Url.EncodeToString(hash.AsSpan(0, 18));
    }

    public static bool IsValid(string? key) =>
        !string.IsNullOrWhiteSpace(key)
        && key.Length is >= 10 and <= 64
        && (key.StartsWith(GuestPrefix, StringComparison.Ordinal)
            || key.StartsWith(UserPrefix, StringComparison.Ordinal))
        && !key.AsSpan().ContainsAnyExcept(ValidCharacters);

    public static void ThrowIfInvalid(string? key, string paramName = "workspaceKey")
    {
        if (!IsValid(key))
        {
            throw new ArgumentException($"Invalid workspace key '{key}'.", paramName);
        }
    }

    public static bool IsGuest(string? key) =>
        !string.IsNullOrEmpty(key)
        && key.StartsWith(GuestPrefix, StringComparison.Ordinal);

    public static bool IsUser(string? key) =>
        !string.IsNullOrEmpty(key)
        && key.StartsWith(UserPrefix, StringComparison.Ordinal);
}
